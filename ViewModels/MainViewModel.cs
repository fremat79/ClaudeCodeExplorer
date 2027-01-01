using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using Microsoft.Win32;
using ClaudeCodeExplorer.Models;
using ClaudeCodeExplorer.Services;

namespace ClaudeCodeExplorer.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    private readonly CacheService _cache = new();
    private readonly SearchIndexService _index = new();
    private readonly ObservableCollection<ConversationInfo> _conversations = new();

    /// <summary>Pin categories in display order; written back to pins.json on every change.</summary>
    private readonly List<PinCategory> _pinCategories = PinService.Load();

    /// <summary>The user's category names in display order (Favorites excluded), for the tile's category menu.</summary>
    public IReadOnlyList<string> CustomCategoryNames => CustomCategories().Select(k => k.Name).ToList();

    /// <summary>Session ids matching the current query via the full-text index (added to the filter).</summary>
    private HashSet<string> _ftsIds = new(StringComparer.Ordinal);
    private CancellationTokenSource? _indexCts;
    private Task? _indexTask;
    private bool _isRebuilding;

    /// <summary>Normalised query terms (accent/case-folded), computed once per query — not per item.</summary>
    private string[] _queryTerms = Array.Empty<string>();
    /// <summary>Coalesces keystrokes so filtering runs once the user pauses, not on every key.</summary>
    private readonly DispatcherTimer _searchDebounce;

    /// <summary>Max tiles rendered for a search. Caps the (non-virtualized) render cost per keystroke.</summary>
    private const int MaxSearchResults = 120;
    /// <summary>Remaining slots for the current filter pass; decremented as items pass the filter.</summary>
    private int _matchBudget;

    private bool _useFullTextSearch = SettingsService.GetFullTextEnabled();
    /// <summary>
    /// When true, search also consults the SQLite full-text index (whole conversation body) and the
    /// index is built/kept in the background. Off by default; the choice is persisted across runs.
    /// </summary>
    public bool UseFullTextSearch
    {
        get => _useFullTextSearch;
        set
        {
            if (!SetProperty(ref _useFullTextSearch, value)) return;
            SettingsService.SetFullTextEnabled(value);

            // Pure query-time discriminator: the index is always built/maintained in the background
            // (see LoadAsync). With no active query the toggle can't change what's shown → do nothing.
            if (_queryTerms.Length == 0) return;

            // Re-filter through the debounce timer so the click returns instantly (no synchronous
            // re-render on the UI thread). ApplySearch reads the current flag, so on/off both work.
            _searchDebounce.Stop();
            _searchDebounce.Start();
        }
    }

    /// <summary>Filtered + sorted view bound by the UI.</summary>
    public ICollectionView ConversationsView { get; }

    private string _searchText = "";
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value)) return;
            // Debounce: (re)start the timer; the actual filtering runs once typing settles.
            _searchDebounce.Stop();
            _searchDebounce.Start();
        }
    }

    /// <summary>
    /// Applies the current query: normalises the terms once, refreshes the view (metadata match),
    /// then launches the async full-text query which may add more results.
    /// </summary>
    private void ApplySearch()
    {
        _queryTerms = TextNormalizer.Normalize(_searchText)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        _ftsIds = new HashSet<string>(StringComparer.Ordinal);
        RefreshResults();
        _ = RunFtsQueryAsync(_searchText);
    }

    /// <summary>
    /// Re-applies the filter and updates the status. Resets the per-pass match budget first so the
    /// filter renders at most <see cref="MaxSearchResults"/> tiles — bounding the (non-virtualized)
    /// render cost of each keystroke.
    /// </summary>
    private void RefreshResults()
    {
        _matchBudget = MaxSearchResults;
        ConversationsView.Refresh();
        UpdateSearchStatus();
    }

    /// <summary>
    /// Re-renders after conversations were added or removed (rescan / deletions). Goes through
    /// <see cref="RefreshResults"/> so an active search gets a fresh result cap — a bare
    /// <c>ConversationsView.Refresh()</c> would reuse the budget already spent and hide tiles.
    /// Also re-syncs the selection state (removed items raise no change) and re-anchors the
    /// retention threshold, since the oldest conversation may have just been removed.
    /// </summary>
    private void RefreshAfterCollectionChange()
    {
        ApplyPins();
        RefreshResults();
        HasSelection = _conversations.Any(c => c.IsSelected);
        ApplyDefaultRetentionDays();
    }

    /// <summary>Reports how many conversations match, and whether the shown set was capped.</summary>
    private void UpdateSearchStatus()
    {
        if (_queryTerms.Length == 0 && _ftsIds.Count == 0) { UpdateCountStatus(); return; }

        int total = 0;
        foreach (var c in _conversations)
            if (Matches(c)) total++;

        StatusText = total > MaxSearchResults
            ? $"Showing {MaxSearchResults} of {total} matches — refine to see more"
            : $"{total} match{(total == 1 ? "" : "es")}";
    }

    private bool _isLoading;
    public bool IsLoading
    {
        get => _isLoading;
        set => SetProperty(ref _isLoading, value);
    }

    private string _statusText = "";
    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    private bool _hasSelection;
    /// <summary>True when at least one conversation is checked — drives the "Delete selected" button's enabled state.</summary>
    public bool HasSelection
    {
        get => _hasSelection;
        private set => SetProperty(ref _hasSelection, value);
    }

    private bool _isIndexing;
    /// <summary>True while the full-text index is being (re)built — drives the progress strip's visibility.</summary>
    public bool IsIndexing
    {
        get => _isIndexing;
        private set => SetProperty(ref _isIndexing, value);
    }

    private double _indexingProgress;
    /// <summary>Full-text index build progress, 0–100.</summary>
    public double IndexingProgress
    {
        get => _indexingProgress;
        private set => SetProperty(ref _indexingProgress, value);
    }

    private string _indexingText = "";
    /// <summary>Human-readable index progress, e.g. "Indexing full-text search: 42% (296/700)".</summary>
    public string IndexingText
    {
        get => _indexingText;
        private set => SetProperty(ref _indexingText, value);
    }

    private bool _retentionUserSet;
    private int _retentionDays = 1;
    /// <summary>Age threshold (in days) for the "delete older than" maintenance action. Never below 1.</summary>
    public int RetentionDays
    {
        get => _retentionDays;
        set
        {
            _retentionUserSet = true; // a manual change; don't override it on refresh
            SetProperty(ref _retentionDays, Math.Max(1, value)); // clamp: no negatives / no 0
        }
    }

    /// <summary>
    /// Defaults the retention threshold to the age (in whole days) of the oldest conversation, so
    /// "Delete older" would include it. Re-run after every deletion (not just on load/refresh) so
    /// repeated "Delete older" clicks cascade inward onto the next-oldest survivor instead of
    /// leaving a stale threshold behind. Skipped once the user has set the value manually.
    /// </summary>
    private void ApplyDefaultRetentionDays()
    {
        if (_retentionUserSet || _conversations.Count == 0) return;
        var now = DateTime.UtcNow;
        double maxAgeDays = _conversations.Max(c => (now - c.LastActivityUtc).TotalDays);
        int days = Math.Max(1, (int)Math.Floor(maxAgeDays));
        if (SetProperty(ref _retentionDays, days, nameof(RetentionDays))) { /* notified */ }
    }

    // --- Config inspector (split panel) ---
    private bool _isInspectorOpen;
    /// <summary>Whether the right-hand config inspector panel is shown.</summary>
    public bool IsInspectorOpen
    {
        get => _isInspectorOpen;
        private set => SetProperty(ref _isInspectorOpen, value);
    }

    private string _inspectorTitle = "";
    /// <summary>Folder whose Claude config is being inspected.</summary>
    public string InspectorTitle
    {
        get => _inspectorTitle;
        private set => SetProperty(ref _inspectorTitle, value);
    }

    /// <summary>Root nodes of the effective-config tree shown in the inspector.</summary>
    public ObservableCollection<ConfigNode> InspectorNodes { get; } = new();

    private double _lastInspectorWidth = 460;
    private GridLength _inspectorColumnWidth = new(0);
    /// <summary>
    /// Width of the inspector column, bound TwoWay so the GridSplitter can resize it and we can
    /// collapse it to 0 on close (which makes the panel disappear entirely).
    /// </summary>
    public GridLength InspectorColumnWidth
    {
        get => _inspectorColumnWidth;
        set => SetProperty(ref _inspectorColumnWidth, value);
    }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand ResumeCommand { get; }
    public RelayCommand OpenTerminalCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand CopyIdCommand { get; }
    public RelayCommand ExportCommand { get; }
    public RelayCommand ExportSelectedCommand { get; }
    public RelayCommand ImportCommand { get; }
    public RelayCommand DeleteCommand { get; }
    public RelayCommand ToggleFavoriteCommand { get; }
    public RelayCommand ToggleCategoryCommand { get; }
    public RelayCommand MoveToNewCategoryCommand { get; }
    public RelayCommand UnpinCommand { get; }
    public RelayCommand RenameCategoryCommand { get; }
    public RelayCommand DeleteCategoryCommand { get; }
    public RelayCommand MoveCategoryUpCommand { get; }
    public RelayCommand MoveCategoryDownCommand { get; }
    public RelayCommand DeleteEmptyCommand { get; }
    public RelayCommand DeleteOlderCommand { get; }
    public RelayCommand IncrementDaysCommand { get; }
    public RelayCommand DecrementDaysCommand { get; }
    public RelayCommand SelectAllInGroupCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }
    public RelayCommand DeleteSelectedCommand { get; }
    public RelayCommand RebuildIndexCommand { get; }
    public RelayCommand InspectSettingsCommand { get; }
    public RelayCommand CloseInspectorCommand { get; }
    public RelayCommand OpenConfigFileCommand { get; }
    public RelayCommand CopyValueCommand { get; }

    public MainViewModel()
    {
        ConversationsView = CollectionViewSource.GetDefaultView(_conversations);
        // Pinned conversations sort first, by category position: groups are laid out in the order
        // of their first item, so this is what stacks the pin categories above every project group.
        ConversationsView.SortDescriptions.Add(
            new SortDescription(nameof(ConversationInfo.PinOrder), ListSortDirection.Ascending));
        ConversationsView.SortDescriptions.Add(
            new SortDescription(nameof(ConversationInfo.LastActivityUtc), ListSortDirection.Descending));
        // Group by the full working directory (unique), then we display the project's
        // last path segment in the header via PathLeafConverter. Pinned conversations are
        // grouped by their category instead (see ConversationInfo.GroupKey). Filter is applied
        // before grouping, so groups with no matching items simply do not appear.
        ConversationsView.GroupDescriptions.Add(
            new PropertyGroupDescription(nameof(ConversationInfo.GroupKey)));
        ConversationsView.Filter = FilterPredicate;

        _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _searchDebounce.Tick += (_, _) => { _searchDebounce.Stop(); ApplySearch(); };

        RefreshCommand = new RelayCommand(_ => _ = LoadAsync());
        ResumeCommand = new RelayCommand(p => Run(() => { if (p is ConversationInfo c) TerminalLauncher.Resume(c); }));
        OpenTerminalCommand = new RelayCommand(p => Run(() => { if (p is ConversationInfo c) TerminalLauncher.OpenTerminal(c); }));
        OpenFolderCommand = new RelayCommand(p => Run(() => { if (p is ConversationInfo c) TerminalLauncher.OpenInExplorer(c); }));
        CopyIdCommand = new RelayCommand(p => Run(() => { if (p is ConversationInfo c) Clipboard.SetText(c.SessionId); }));
        ExportCommand = new RelayCommand(p => Run(() => { if (p is ConversationInfo c) ExportConversation(c); }));
        ExportSelectedCommand = new RelayCommand(_ => Run(ExportSelected));
        ImportCommand = new RelayCommand(_ => Run(ImportSessions));
        DeleteCommand = new RelayCommand(p => Run(() => { if (p is ConversationInfo c) Delete(c); }));
        ToggleFavoriteCommand = new RelayCommand(p => Run(() => { if (p is ConversationInfo c) ToggleFavorite(c); }));
        ToggleCategoryCommand = new RelayCommand(p => Run(() => { if (p is (ConversationInfo c, string category)) ToggleCategory(c, category); }));
        MoveToNewCategoryCommand = new RelayCommand(p => Run(() => { if (p is ConversationInfo c) MoveToNewCategory(c); }));
        UnpinCommand = new RelayCommand(p => Run(() => { if (p is ConversationInfo c) Unpin(c); }));
        RenameCategoryCommand = new RelayCommand(p => Run(() => { if (p is string name) RenameCategory(name); }));
        DeleteCategoryCommand = new RelayCommand(p => Run(() => { if (p is string name) DeleteCategory(name); }));
        MoveCategoryUpCommand = new RelayCommand(
            p => Run(() => { if (p is string name) MoveCategory(name, -1); }),
            p => p is string name && CustomCategoryIndex(name) > 0);
        MoveCategoryDownCommand = new RelayCommand(
            p => Run(() => { if (p is string name) MoveCategory(name, +1); }),
            p => p is string name && CustomCategoryIndex(name) is var i && i >= 0 && i < CustomCategories().Count - 1);
        DeleteEmptyCommand = new RelayCommand(_ => Run(DeleteEmpty));
        DeleteOlderCommand = new RelayCommand(_ => Run(DeleteOlder));
        IncrementDaysCommand = new RelayCommand(_ => RetentionDays++);
        DecrementDaysCommand = new RelayCommand(_ => RetentionDays--);
        SelectAllInGroupCommand = new RelayCommand(SelectAllInGroup);
        ClearSelectionCommand = new RelayCommand(_ => ClearSelection());
        DeleteSelectedCommand = new RelayCommand(_ => Run(DeleteSelected));
        RebuildIndexCommand = new RelayCommand(_ => _ = RebuildIndexAsync());
        InspectSettingsCommand = new RelayCommand(InspectSettings);
        CloseInspectorCommand = new RelayCommand(_ => CloseInspector());
        OpenConfigFileCommand = new RelayCommand(
            p => Run(() => OpenPath((p as ConfigNode)?.FilePath ?? p as string)),
            p => (p as ConfigNode)?.CanOpen == true || (p is string s && !string.IsNullOrEmpty(s)));
        CopyValueCommand = new RelayCommand(p => Run(() => { if (p is ConfigNode n) Clipboard.SetText(n.DisplayValue); }));

        _cache.Load();
        _ = LoadAsync();
    }

    private bool FilterPredicate(object obj)
    {
        if (_queryTerms.Length == 0) return true;   // no active query → show everything
        if (obj is not ConversationInfo c) return false;
        if (!Matches(c)) return false;

        // Pinned conversations sit on top: always show a matching one, without spending the cap on it.
        if (c.IsPinned) return true;

        // Cap the number of rendered results so a broad query doesn't materialise hundreds of
        // (non-virtualized) tiles per keystroke. The source is recency-desc, so we keep the newest.
        if (_matchBudget <= 0) return false;
        _matchBudget--;
        return true;
    }

    /// <summary>
    /// Whether a conversation matches the current query: every pre-normalised term present in the
    /// metadata blob (computed once per query), or a full-text hit from the background index.
    /// </summary>
    private bool Matches(ConversationInfo c)
    {
        var blob = c.NormalizedSearchBlob;
        foreach (var t in _queryTerms)
        {
            if (!blob.Contains(t, StringComparison.Ordinal))
                return _ftsIds.Contains(c.SessionId);
        }
        return true;
    }

    /// <summary>Runs the full-text query off the UI thread and, if still current, folds the hits into the view.</summary>
    private async Task RunFtsQueryAsync(string query)
    {
        if (!_useFullTextSearch) return; // full-text is opt-in
        var q = query?.Trim() ?? "";
        if (q.Length < 2) return; // too short to be worth a full-text pass

        HashSet<string> ids;
        try { ids = await Task.Run(() => _index.Search(q)); }
        catch { return; }

        // Discard if the user has typed more since this query was issued.
        if (!string.Equals(_searchText.Trim(), q, StringComparison.Ordinal)) return;

        // Only re-filter if the full-text hits actually change the set (avoids a redundant reset).
        if (_ftsIds.SetEquals(ids)) return;

        _ftsIds = ids;
        RefreshResults();
    }

    private async Task LoadAsync()
    {
        IsLoading = true;
        StatusText = "Scanning ~/.claude/projects …";
        try
        {
            var list = await Task.Run(() => ProjectScanner.Scan(_cache));

            foreach (var c in _conversations) c.PropertyChanged -= OnConversationPropertyChanged;
            _conversations.Clear();
            foreach (var c in list)
            {
                c.PropertyChanged += OnConversationPropertyChanged;
                _conversations.Add(c);
            }
            RefreshAfterCollectionChange();

            if (list.Count == 0)
            {
                StatusText = Directory.Exists(ProjectScanner.ProjectsRoot)
                    ? "No conversations found."
                    : $"Folder not found: {ProjectScanner.ProjectsRoot}";
            }
        }
        catch (Exception ex)
        {
            StatusText = "Error: " + ex.Message;
        }
        finally
        {
            IsLoading = false;
        }

        // Always build/maintain the full-text index in the background (incremental), regardless of
        // the checkbox — which is only a query-time discriminator. So the index is ready when needed.
        StartIndexing();
    }

    /// <summary>Fire-and-forget background index build over the current conversations (used after each scan).</summary>
    private void StartIndexing() => _ = RunIndexBuildAsync(cancelPrevious: true);

    /// <summary>
    /// Runs the full-text index build over the current conversations, reporting progress to
    /// <see cref="IsIndexing"/> / <see cref="IndexingProgress"/> / <see cref="IndexingText"/> on the
    /// UI thread. The heavy work is on a background thread, so the UI stays responsive. Awaitable so
    /// callers (e.g. rebuild) can act on completion. Never throws.
    /// </summary>
    private async Task RunIndexBuildAsync(bool cancelPrevious)
    {
        if (cancelPrevious)
        {
            _indexCts?.Cancel();
            if (_indexTask is not null) { try { await _indexTask; } catch { } }
        }

        _indexCts = new CancellationTokenSource();
        var token = _indexCts.Token;

        var snapshot = _conversations.ToList();
        if (snapshot.Count == 0) { IsIndexing = false; return; }

        // Progress<T> created here captures the UI SynchronizationContext, so the callback is safe.
        var progress = new Progress<(int done, int total)>(p =>
        {
            IndexingProgress = p.total == 0 ? 100 : 100.0 * p.done / p.total;
            IndexingText = $"Indexing full-text search: {(int)IndexingProgress}% ({p.done}/{p.total})";
            IsIndexing = p.done < p.total;
        });

        IsIndexing = true;
        IndexingProgress = 0;
        IndexingText = "Indexing full-text search…";

        _indexTask = _index.BuildAsync(snapshot, progress, token);
        try { await _indexTask; } catch { /* build is best-effort */ }
    }

    /// <summary>
    /// Rebuilds the full-text index from scratch: cancels any running build, closes and deletes the
    /// DB, then re-indexes everything with visible progress, and finally reports a summary.
    /// </summary>
    private async Task RebuildIndexAsync()
    {
        if (_isRebuilding) return;
        _isRebuilding = true;
        try
        {
            // A/B: stop the current build and delete the database (off the UI thread).
            _indexCts?.Cancel();
            if (_indexTask is not null) { try { await _indexTask; } catch { } }
            await Task.Run(() => _index.DeleteDatabase());

            // C: reindex everything from scratch, progress shown on the bottom status bar.
            await RunIndexBuildAsync(cancelPrevious: false);

            // D: summary.
            int convs = _conversations.Count;
            int folders = _conversations
                .Select(c => c.WorkingDirectory)
                .Where(w => !string.IsNullOrWhiteSpace(w))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
            MessageBox.Show(
                $"Full-text index rebuilt.\n\n{convs} conversation{(convs == 1 ? "" : "s")} indexed "
                + $"across {folders} folder{(folders == 1 ? "" : "s")}.",
                "Claude Code Explorer", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Could not rebuild the index:\n\n" + ex.Message,
                "Claude Code Explorer", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _isRebuilding = false;
        }
    }

    private void Delete(ConversationInfo c)
    {
        var answer = MessageBox.Show(
            "Permanently delete this conversation?\n\n"
            + c.Title + "\n\n"
            + "This removes the session file from disk and cannot be undone.",
            "Claude Code Explorer",
            MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (answer != MessageBoxResult.Yes) return;

        RemoveConversationCore(c);
        RefreshAfterCollectionChange();
    }

    /// <summary>
    /// The star: puts a conversation in Favorites (moving it out of any category), or takes it out
    /// again when it is already there.
    /// </summary>
    private void ToggleFavorite(ConversationInfo c)
    {
        if (c.IsFavorite) Unpin(c);
        else PinInto(c, PinService.FavoritesCategory);
    }

    /// <summary>
    /// Category menu entry: moves a conversation into one of the user's categories (out of Favorites
    /// or another category). Picking the category it is already in takes it out, so the entry toggles.
    /// </summary>
    private void ToggleCategory(ConversationInfo c, string category)
    {
        if (string.Equals(c.PinCategory, category, StringComparison.Ordinal)) { Unpin(c); return; }
        PinInto(c, category);
    }

    /// <summary>Asks for a name and moves the conversation into that category, creating it if needed.</summary>
    private void MoveToNewCategory(ConversationInfo c)
    {
        var name = AskCategoryName("New category", "");
        if (name is null) return;
        // Reuse an existing category of that name (any casing); "favorites" means the star's category.
        name = FindCategory(name)?.Name ?? (PinService.IsFavorites(name) ? PinService.FavoritesCategory : name);
        if (name != c.PinCategory) PinInto(c, name);
    }

    private void PinInto(ConversationInfo c, string category)
    {
        RemovePin(c.SessionId);
        var target = FindCategory(category);
        if (target is null)
        {
            target = new PinCategory { Name = category };
            _pinCategories.Add(target); // new categories go below the existing ones
        }
        target.SessionIds.Add(c.SessionId);
        SavePins();
    }

    private void Unpin(ConversationInfo c)
    {
        RemovePin(c.SessionId);
        SavePins();
    }

    private void RenameCategory(string name)
    {
        var category = FindCustomCategory(name);
        if (category is null) return;
        var newName = AskCategoryName("Rename category", category.Name);
        if (newName is null || newName == category.Name) return;

        var clash = FindCategory(newName);
        if (PinService.IsFavorites(newName) || (clash is not null && clash != category))
        {
            MessageBox.Show($"The name \"{newName}\" is already taken.", "Claude Code Explorer",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        category.Name = newName;
        SavePins();
    }

    /// <summary>Removes a category after confirmation. Its conversations are only unpinned, never deleted.</summary>
    private void DeleteCategory(string name)
    {
        var category = FindCustomCategory(name);
        if (category is null) return;

        var answer = MessageBox.Show(
            $"Delete the category \"{category.Name}\"?\n\n"
            + "Its conversations are only unpinned and go back to their project folders. "
            + "Nothing is deleted from disk.",
            "Claude Code Explorer",
            MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes) return;

        _pinCategories.Remove(category);
        SavePins();
    }

    /// <summary>Swaps a category with its neighbour among the user's categories (Favorites stays first regardless).</summary>
    private void MoveCategory(string name, int delta)
    {
        var custom = CustomCategories();
        int from = custom.FindIndex(k => SameName(k.Name, name)), to = from + delta;
        if (from < 0 || to < 0 || to >= custom.Count) return;
        int a = _pinCategories.IndexOf(custom[from]), b = _pinCategories.IndexOf(custom[to]);
        (_pinCategories[a], _pinCategories[b]) = (_pinCategories[b], _pinCategories[a]);
        SavePins();
    }

    /// <summary>The user's own categories in display order, i.e. all but Favorites.</summary>
    private List<PinCategory> CustomCategories() =>
        _pinCategories.Where(k => !PinService.IsFavorites(k.Name)).ToList();

    private int CustomCategoryIndex(string name) => CustomCategories().FindIndex(k => SameName(k.Name, name));

    private PinCategory? FindCategory(string name) => _pinCategories.FirstOrDefault(k => SameName(k.Name, name));

    /// <summary>A user category by name; never Favorites, which can't be renamed, moved or deleted.</summary>
    private PinCategory? FindCustomCategory(string name) => PinService.IsFavorites(name) ? null : FindCategory(name);

    /// <summary>Category names are unique ignoring case, so "Work" and "work" are the same category.</summary>
    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Takes a session out of every category. A category left empty is dropped: categories only
    /// exist as groups of pinned conversations, so an empty one would be invisible and unmanageable.
    /// </summary>
    private void RemovePin(string sessionId)
    {
        foreach (var k in _pinCategories)
            k.SessionIds.RemoveAll(id => string.Equals(id, sessionId, StringComparison.Ordinal));
        _pinCategories.RemoveAll(k => k.SessionIds.Count == 0);
    }

    /// <summary>Persists the categories, re-stamps the tiles and re-sorts the view.</summary>
    private void SavePins()
    {
        PinService.Save(_pinCategories);
        ApplyPins();
        RefreshResults();
    }

    /// <summary>
    /// Stamps each conversation with its pin category and that category's position (the first sort
    /// key): Favorites always 0, the user's categories after it in list order.
    /// </summary>
    private void ApplyPins()
    {
        var pins = new Dictionary<string, (string Name, int Order)>(StringComparer.Ordinal);
        for (int i = 0; i < _pinCategories.Count; i++)
        {
            var category = _pinCategories[i];
            int order = PinService.IsFavorites(category.Name) ? 0 : i + 1;
            foreach (var id in category.SessionIds)
                pins.TryAdd(id, (category.Name, order)); // one category per session: first wins
        }

        foreach (var c in _conversations)
        {
            var pinned = pins.TryGetValue(c.SessionId, out var pin);
            c.PinCategory = pinned ? pin.Name : null;
            c.PinOrder = pinned ? pin.Order : int.MaxValue;
        }
    }

    /// <summary>Prompts for a category name; null when cancelled or left blank.</summary>
    private static string? AskCategoryName(string title, string initial)
    {
        var name = InputDialog.Ask(Application.Current?.MainWindow, title, "Category name:", initial)?.Trim();
        return string.IsNullOrEmpty(name) ? null : name;
    }

    /// <summary>Delete every conversation with no messages, after a single confirmation.</summary>
    private void DeleteEmpty()
    {
        var empties = _conversations.Where(c => c.MessageCount == 0).ToList();
        if (empties.Count == 0)
        {
            MessageBox.Show("No empty conversations to delete.", "Claude Code Explorer",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var answer = MessageBox.Show(
            $"Delete {empties.Count} empty conversation{(empties.Count == 1 ? "" : "s")}?\n\n"
            + "This removes the session files from disk and cannot be undone.",
            "Claude Code Explorer",
            MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (answer != MessageBoxResult.Yes) return;

        foreach (var c in empties) RemoveConversationCore(c);
        RefreshAfterCollectionChange();
    }

    /// <summary>
    /// Delete every conversation whose last activity is older than <see cref="RetentionDays"/>,
    /// after a confirmation that reports the count and the folders that will be affected.
    /// </summary>
    private void DeleteOlder()
    {
        var cutoff = DateTime.UtcNow.AddDays(-RetentionDays);
        var old = _conversations.Where(c => c.LastActivityUtc < cutoff).ToList();
        if (old.Count == 0)
        {
            MessageBox.Show($"No conversations older than {RetentionDays} days.", "Claude Code Explorer",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Summarise the working directories the doomed conversations live in.
        var folders = old
            .GroupBy(c => string.IsNullOrWhiteSpace(c.WorkingDirectory) ? "(unknown folder)" : c.WorkingDirectory)
            .OrderByDescending(g => g.Count())
            .ToList();

        const int maxShown = 20;
        var lines = folders.Take(maxShown).Select(g => $"  • {g.Key}  ({g.Count()})");
        var more = folders.Count > maxShown ? $"\n  …and {folders.Count - maxShown} more folder(s)" : "";

        var answer = MessageBox.Show(
            $"Delete {old.Count} conversation{(old.Count == 1 ? "" : "s")} older than {RetentionDays} days?\n\n"
            + $"Affected folders ({folders.Count}):\n"
            + string.Join("\n", lines) + more
            + "\n\nThis removes the session files from disk and cannot be undone.",
            "Claude Code Explorer",
            MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (answer != MessageBoxResult.Yes) return;

        foreach (var c in old) RemoveConversationCore(c);
        RefreshAfterCollectionChange(); // re-anchors the threshold to the next-oldest survivor, so
                                        // repeated clicks cascade inward (e.g. 400 -> 90 -> 60 days)
    }

    /// <summary>
    /// Toggles selection for every conversation in one folder group: selects all if any are
    /// unselected, otherwise clears the group. The parameter is the group's CollectionViewGroup.
    /// </summary>
    private void SelectAllInGroup(object? parameter)
    {
        if (parameter is not CollectionViewGroup group) return;
        var items = group.Items.OfType<ConversationInfo>().ToList();
        bool allSelected = items.Count > 0 && items.All(c => c.IsSelected);
        foreach (var c in items) c.IsSelected = !allSelected;
    }

    /// <summary>Opens the config inspector split panel for a folder group (its WorkingDirectory).</summary>
    private void InspectSettings(object? parameter)
    {
        if (parameter is not CollectionViewGroup group) return;
        var folder = group.Name as string ?? "";
        if (group.Items.FirstOrDefault() is ConversationInfo { IsPinned: true }) return; // a pin category spans many folders

        InspectorNodes.Clear();
        foreach (var node in ClaudeConfigInspector.Inspect(folder))
            InspectorNodes.Add(node);

        InspectorTitle = string.IsNullOrWhiteSpace(folder) ? "(unknown folder)" : folder;
        if (InspectorColumnWidth.Value <= 0)
            InspectorColumnWidth = new GridLength(_lastInspectorWidth); // restore last width
        IsInspectorOpen = true;
    }

    private void CloseInspector()
    {
        if (InspectorColumnWidth.IsAbsolute && InspectorColumnWidth.Value > 0)
            _lastInspectorWidth = InspectorColumnWidth.Value; // remember for next open
        InspectorColumnWidth = new GridLength(0);
        IsInspectorOpen = false;
    }

    private static void OpenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path))) return;
        Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
    }

    private void ClearSelection()
    {
        foreach (var c in _conversations) c.IsSelected = false;
    }

    /// <summary>
    /// Delete every checked conversation (across all folders, ignoring the search filter),
    /// after a confirmation reporting the count and the affected folders.
    /// </summary>
    private void DeleteSelected()
    {
        var selected = _conversations.Where(c => c.IsSelected).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("No conversations selected.", "Claude Code Explorer",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var folders = selected
            .GroupBy(c => string.IsNullOrWhiteSpace(c.WorkingDirectory) ? "(unknown folder)" : c.WorkingDirectory)
            .OrderByDescending(g => g.Count())
            .ToList();

        const int maxShown = 20;
        var lines = folders.Take(maxShown).Select(g => $"  • {g.Key}  ({g.Count()})");
        var more = folders.Count > maxShown ? $"\n  …and {folders.Count - maxShown} more folder(s)" : "";

        var answer = MessageBox.Show(
            $"Delete {selected.Count} selected conversation{(selected.Count == 1 ? "" : "s")}?\n\n"
            + $"Affected folders ({folders.Count}):\n"
            + string.Join("\n", lines) + more
            + "\n\nThis removes the session files from disk and cannot be undone.",
            "Claude Code Explorer",
            MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (answer != MessageBoxResult.Yes) return;

        foreach (var c in selected) RemoveConversationCore(c);
        RefreshAfterCollectionChange();
    }

    /// <summary>
    /// Removes one conversation from disk, cache and the in-memory collection. No dialog and no
    /// status update, so it can back both the single-item delete and the bulk maintenance actions.
    /// </summary>
    private void RemoveConversationCore(ConversationInfo c)
    {
        if (File.Exists(c.FilePath))
            File.Delete(c.FilePath);

        // If that was the last session stored under ~/.claude/projects/<encoded>,
        // remove the now-empty project folder too. This is the storage folder, NOT
        // the real working directory the conversation ran in.
        TryRemoveEmptyProjectFolder(c.FilePath);

        _cache.Remove(c.FilePath);
        _index.Remove(c.SessionId);   // drop it from the full-text index too (best-effort)
        if (c.IsPinned)
        {
            RemovePin(c.SessionId); // no stale pin left behind
            PinService.Save(_pinCategories);
        }
        c.PropertyChanged -= OnConversationPropertyChanged;
        _conversations.Remove(c);
    }

    /// <summary>Keeps <see cref="HasSelection"/> in sync as tiles are checked/unchecked.</summary>
    private void OnConversationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConversationInfo.IsSelected))
            HasSelection = _conversations.Any(c => c.IsSelected);
    }

    private void UpdateCountStatus()
    {
        var n = _conversations.Count;
        StatusText = n == 0 ? "No conversations found." : $"{n} conversation{(n == 1 ? "" : "s")}";
    }

    /// <summary>
    /// Removes the ~/.claude/projects/&lt;encoded&gt; folder that stored a session, but only
    /// once it holds no more .jsonl transcripts. Guarded so it can only ever delete a
    /// folder that sits directly under <see cref="ProjectScanner.ProjectsRoot"/>.
    /// </summary>
    private static void TryRemoveEmptyProjectFolder(string sessionFilePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(sessionFilePath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;

            var parent = Path.GetDirectoryName(dir);
            if (parent is null) return;

            var projectsRoot = Path.GetFullPath(ProjectScanner.ProjectsRoot).TrimEnd('\\', '/');
            if (!string.Equals(Path.GetFullPath(parent).TrimEnd('\\', '/'), projectsRoot,
                    StringComparison.OrdinalIgnoreCase))
                return; // not a project-storage folder – leave it alone

            // Other conversations still live here? Keep the folder.
            if (Directory.EnumerateFiles(dir, "*.jsonl", SearchOption.TopDirectoryOnly).Any())
                return;

            Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup – never let it block the conversation deletion.
        }
    }

    /// <summary>
    /// Packs one conversation into a zip bundle (transcript + its original working directory) so
    /// it can be imported on another machine.
    /// </summary>
    private void ExportConversation(ConversationInfo c)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Export conversation",
            FileName = c.SessionId + ".zip",
            DefaultExt = ".zip",
            AddExtension = true,
            Filter = "Session bundle (*.zip)|*.zip"
        };
        if (dlg.ShowDialog() is not true) return;

        SessionTransfer.Export(new[] { c }, dlg.FileName);
    }

    /// <summary>Packs every checked conversation into a single zip bundle.</summary>
    private void ExportSelected()
    {
        var selected = _conversations.Where(c => c.IsSelected).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("No conversations selected.", "Claude Code Explorer",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "Export conversations",
            FileName = $"conversations-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
            DefaultExt = ".zip",
            AddExtension = true,
            Filter = "Session bundle (*.zip)|*.zip"
        };
        if (dlg.ShowDialog() is not true) return;

        SessionTransfer.Export(selected, dlg.FileName);
    }

    /// <summary>
    /// Restores a bundle created on another machine: by default every session lands under
    /// ~/.claude/projects/&lt;encoded original folder&gt; so resume behaves exactly as on the
    /// exporting machine. Source folders that do not exist on this machine can be remapped to
    /// a local folder (or skipped) before anything is written. Then re-scans so the new
    /// sessions show up.
    /// </summary>
    private void ImportSessions()
    {
        var dlg = new OpenFileDialog
        {
            Filter = "Session bundle (*.zip)|*.zip|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog() is not true) return;

        var preview = SessionTransfer.Peek(dlg.FileName);
        if (preview.Count == 0)
        {
            MessageBox.Show("No conversations found in this file.", "Claude Code Explorer",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var answer = MessageBox.Show(
            $"Import {preview.Count} conversation{(preview.Count == 1 ? "" : "s")} from this bundle?\n\n"
            + "Each session is restored under its original folder, exactly as on the exporting "
            + "machine. If that folder does not exist here you can point it to a local folder "
            + "or skip the session. Sessions already present on this machine are skipped.",
            "Claude Code Explorer",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        var mapping = BuildFolderMapping(preview.Sessions);
        if (mapping is null) return; // user cancelled the mapping dialog: abort the whole import

        var results = SessionTransfer.Import(dlg.FileName, mapping);
        var imported = results.Count(r => r.Outcome == ImportOutcome.Imported);
        var present = results.Count(r => r.Outcome == ImportOutcome.AlreadyPresent);
        var unmapped = results.Count(r => r.Outcome == ImportOutcome.Unmapped);
        var failed = results.Count(r => r.Outcome == ImportOutcome.Unrestorable);

        if (imported > 0)
            _ = LoadAsync();

        var extra = new[]
        {
            present > 0 ? $"\n{present} skipped (already present on this machine)" : null,
            unmapped > 0 ? $"\n{unmapped} skipped (source folder not mapped)" : null,
            failed > 0 ? $"\n{failed} could not be restored (original folder unknown)" : null,
        }
        .Where(s => s is not null)
        .ToList();

        MessageBox.Show(
            (imported > 0
                ? $"{imported} conversation{(imported == 1 ? "" : "s")} imported."
                : "No new conversations to import.") + string.Join("\n", extra),
            "Claude Code Explorer",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>
    /// Assembles the source-folder mapping handed to <see cref="SessionTransfer.Import"/>:
    /// source folders that exist on this machine map to themselves (no prompt, no UI); the
    /// missing ones go through the mapping dialog, where the user picks a destination for
    /// each (or leaves it empty to skip). Returns <c>null</c> when the dialog is cancelled.
    /// </summary>
    private static Dictionary<string, string>? BuildFolderMapping(IReadOnlyList<BundleSession> sessions)
    {
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal);
        var missing = new List<(string Source, int Sessions)>();
        foreach (var group in sessions
                     .Where(s => s.SourceWorkingDirectory.Length > 0)
                     .GroupBy(s => s.SourceWorkingDirectory, StringComparer.Ordinal))
        {
            var source = group.Key;
            if (Directory.Exists(source))
            {
                mapping[source] = source; // exists here: restore as-is, nothing to ask
                continue;
            }
            mapping[source] = "";
            missing.Add((source, group.Count()));
        }
        if (missing.Count == 0)
            return mapping;

        var chosen = FolderMappingDialog.Show(missing);
        if (chosen is null) return null; // user cancelled: abort the whole import
        foreach (var (source, target) in chosen)
            mapping[source] = target;
        return mapping;
    }

    private static void Run(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Claude Code Explorer",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
