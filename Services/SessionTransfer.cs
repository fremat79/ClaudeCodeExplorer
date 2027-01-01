using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using ClaudeCodeExplorer.Models;

namespace ClaudeCodeExplorer.Services;

/// <summary>
/// Packs conversations into a portable zip bundle and unpacks a bundle created on another
/// machine. The bundle carries the raw transcripts (<c>&lt;sessionId&gt;.jsonl</c>) plus a
/// <c>manifest.json</c> that remembers each session's original working directory; pins and
/// settings stay machine-local. On import each session is restored under
/// <c>~/.claude/projects/&lt;encoded original folder&gt;</c> — the same storage location the
/// exporting machine used, which is what makes <c>claude --resume &lt;id&gt;</c> resolve on
/// the receiving machine too.
/// </summary>
public static class SessionTransfer
{
    private const string ManifestName = "manifest.json";
    private const int ManifestVersion = 1;

    /// <summary>Creates the bundle at <paramref name="zipPath"/>: one <c>&lt;sessionId&gt;.jsonl</c> per conversation plus the manifest.</summary>
    public static void Export(IEnumerable<ConversationInfo> conversations, string zipPath)
    {
        var list = conversations.ToList();
        var manifest = new BundleManifest
        {
            Version = ManifestVersion,
            ExportedUtc = DateTimeOffset.UtcNow,
            Sessions = list
                .Select(c => new BundleSession
                {
                    SessionId = c.SessionId,
                    SourceWorkingDirectory = c.WorkingDirectory ?? "",
                })
                .ToList(),
        };

        var stream = new FileStream(zipPath, FileMode.Create);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var manifestEntry = zip.CreateEntry(ManifestName);
            using (var entryStream = manifestEntry.Open())
            {
                var json = JsonSerializer.SerializeToUtf8Bytes(manifest);
                entryStream.Write(json, 0, json.Length);
            }

            foreach (var c in list)
            {
                if (string.IsNullOrEmpty(c.FilePath) || !File.Exists(c.FilePath)) continue;
                var data = File.ReadAllBytes(c.FilePath);
                var sessionEntry = zip.CreateEntry(c.SessionId + ".jsonl");
                using var sessionStream = sessionEntry.Open();
                sessionStream.Write(data, 0, data.Length);
            }
        }
        stream.Dispose();
    }

    /// <summary>Inspects a bundle without extracting anything (empty if the file holds no sessions).</summary>
    public static BundlePreview Peek(string zipPath)
    {
        var preview = new BundlePreview();
        ZipArchive? zip;
        try
        {
            zip = ZipFile.OpenRead(zipPath);
        }
        catch (InvalidDataException)
        {
            return preview; // not a readable zip
        }

        using (zip)
        {
            var manifest = ReadManifest(zip);
            if (manifest is { Sessions.Count: > 0 })
            {
                preview.Sessions.AddRange(manifest.Sessions.Where(s => IsValidSessionId(s.SessionId)));
                return preview;
            }

            // No (usable) manifest — e.g. a hand-made zip of raw transcripts: take what the names say.
            preview.Sessions.AddRange(zip.Entries
                .Where(e => e.Name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                .Select(e => new BundleSession { SessionId = e.Name[..^".jsonl".Length] })
                .Where(s => IsValidSessionId(s.SessionId)));
        }
        return preview;
    }

    /// <summary>
    /// Restores every session in the bundle under <c>~/.claude/projects/&lt;encoded original folder&gt;</c>.
    /// Sessions already present locally are left untouched and reported as skipped.
    /// </summary>
    public static List<ImportedSession> Import(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var manifest = ReadManifest(zip);
        var sourceBySessionId = new Dictionary<string, string>(StringComparer.Ordinal);
        if (manifest is not null)
        {
            foreach (var s in manifest.Sessions)
                sourceBySessionId[s.SessionId] = s.SourceWorkingDirectory ?? "";
        }

        var results = new List<ImportedSession>();
        foreach (var entry in zip.Entries)
        {
            var name = entry.Name;
            if (!name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) continue;

            var sessionId = name[..^".jsonl".Length];
            if (!IsValidSessionId(sessionId)) continue;

            string cwd = sourceBySessionId.GetValueOrDefault(sessionId) ?? "";
            if (string.IsNullOrWhiteSpace(cwd))
                cwd = ReadCwdFromEntry(entry); // no manifest — fall back to the transcript itself

            if (string.IsNullOrWhiteSpace(cwd))
            {
                results.Add(new ImportedSession(sessionId, "", false));
                continue;
            }

            // Same storage folder the exporting machine used: resume works because the session
            // lives exactly where `claude --resume <id>` looks for it (and TerminalLauncher
            // recreates the folder if it does not exist on this machine yet).
            var storageFolder = Path.Combine(ProjectScanner.ProjectsRoot, ProjectScanner.EncodeFolder(cwd));
            Directory.CreateDirectory(storageFolder);
            var destination = Path.Combine(storageFolder, sessionId + ".jsonl");

            if (File.Exists(destination))
            {
                results.Add(new ImportedSession(sessionId, cwd, false));
                continue;
            }

            entry.ExtractToFile(destination, overwrite: false);
            results.Add(new ImportedSession(sessionId, cwd, true));
        }
        return results;
    }

    /// <summary>
    /// Reads the <c>cwd</c> field from the first transcript line that carries it. Capped so a
    /// malformed transcript can never stall the import (a real transcript states it within the
    /// first lines).
    /// </summary>
    private static string ReadCwdFromEntry(ZipArchiveEntry entry)
    {
        try
        {
            using var stream = entry.Open();
            using var reader = new StreamReader(stream);
            for (int line = 0; line < 500; line++)
            {
                var raw = reader.ReadLine();
                if (raw is null || !raw.Contains("\"cwd\"")) continue;

                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    if (doc.RootElement.TryGetProperty("cwd", out var cwd)
                        && cwd.ValueKind == JsonValueKind.String)
                        return cwd.GetString() ?? "";
                }
                catch (JsonException)
                {
                    // Half-written or foreign line — keep scanning.
                }
            }
        }
        catch (IOException)
        {
            // Unreadable entry — report it as unrestorable below instead of failing the batch.
        }
        return "";
    }

    private static BundleManifest? ReadManifest(ZipArchive zip)
    {
        var entry = zip.GetEntry(ManifestName);
        if (entry is null) return null;
        try
        {
            using var stream = entry.Open();
            return JsonSerializer.Deserialize<BundleManifest>(stream);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsValidSessionId(string id) =>
        id.Length is > 0 and < 120 && id.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_');
}

/// <summary>Root of the bundle's <c>manifest.json</c>.</summary>
public sealed class BundleManifest
{
    public int Version { get; set; }
    public DateTimeOffset ExportedUtc { get; set; }
    public List<BundleSession> Sessions { get; set; } = new();
}

/// <summary>One exported session: id plus the working directory it ran in.</summary>
public sealed class BundleSession
{
    public string SessionId { get; set; } = "";
    public string SourceWorkingDirectory { get; set; } = "";
}

/// <summary>What <see cref="SessionTransfer.Peek"/> found in a bundle.</summary>
public sealed class BundlePreview
{
    public List<BundleSession> Sessions { get; } = new();
    public int Count => Sessions.Count;
}

/// <summary>Outcome of restoring one session during <see cref="SessionTransfer.Import"/>.</summary>
public sealed record ImportedSession(string SessionId, string WorkingDirectory, bool Imported);
