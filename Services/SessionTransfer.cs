using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeExplorer.Models;

namespace ClaudeCodeExplorer.Services;

/// <summary>
/// Packs conversations into a portable zip bundle and unpacks a bundle created on another
/// machine. The bundle carries the raw transcripts (<c>&lt;sessionId&gt;.jsonl</c>) plus a
/// <c>manifest.json</c> that remembers each session's original working directory; pins and
/// settings stay machine-local. On import each session is restored so that
/// <c>claude --resume &lt;id&gt;</c> resolves on the receiving machine: by default under
/// <c>~/.claude/projects/&lt;encoded original folder&gt;</c>, or — when a mapping is supplied —
/// under the mapped folder, with every <c>cwd</c> field in the transcript rewritten to match.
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

        using var stream = new FileStream(zipPath, FileMode.Create);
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
    /// Restores every session in the bundle, so that <c>claude --resume &lt;id&gt;</c> resolves on
    /// this machine. For each session, its destination is <paramref name="mapping"/>[source
    /// folder]: map a source to itself to keep the original path, to another folder to relocate
    /// the session (every <c>cwd</c> in the transcript is rewritten to match), or to the empty
    /// string to skip it. Sources not covered by the mapping (e.g. a hand-made zip without
    /// manifest) restore under their original folder; a <c>null</c> mapping keeps that default
    /// for everything. Sessions whose destination already exists are left untouched and
    /// reported as <see cref="ImportOutcome.AlreadyPresent"/>.
    /// </summary>
    public static List<ImportedSession> Import(string zipPath, IReadOnlyDictionary<string, string>? mapping = null)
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
                results.Add(new ImportedSession(sessionId, "", ImportOutcome.Unrestorable));
                continue;
            }

            string target;
            if (mapping is not null && mapping.TryGetValue(cwd, out var mapped))
            {
                if (mapped.Length == 0)
                {
                    // Offered in the mapping dialog but left unmapped: the user chose to skip it.
                    results.Add(new ImportedSession(sessionId, cwd, ImportOutcome.Unmapped));
                    continue;
                }
                target = mapped;
            }
            else
            {
                // Not covered by the mapping — restore under the original folder.
                target = cwd;
            }

            // Storage folder and launch directory must agree with the transcript's `cwd` field,
            // which is why a relocated session also gets its transcripts rewritten (and
            // TerminalLauncher recreates the launch folder on resume if it does not exist yet).
            var storageFolder = Path.Combine(ProjectScanner.ProjectsRoot, ProjectScanner.EncodeFolder(target));
            Directory.CreateDirectory(storageFolder);
            var destination = Path.Combine(storageFolder, sessionId + ".jsonl");

            if (File.Exists(destination))
            {
                results.Add(new ImportedSession(sessionId, target, ImportOutcome.AlreadyPresent));
                continue;
            }

            if (target == cwd)
            {
                entry.ExtractToFile(destination, overwrite: false); // byte-for-byte copy, no rewriting
            }
            else
            {
                RewriteCwd(entry, destination, target);
            }
            results.Add(new ImportedSession(sessionId, target, ImportOutcome.Imported));
        }
        return results;
    }

    /// <summary>Extracts <paramref name="entry"/> to <paramref name="destination"/>, pointing every <c>cwd</c> field at <paramref name="newCwd"/>.</summary>
    private static void RewriteCwd(ZipArchiveEntry entry, string destination, string newCwd)
    {
        using var reader = new StreamReader(entry.Open());
        using var writer = new StreamWriter(destination);
        string? line;
        while ((line = reader.ReadLine()) is not null)
            writer.WriteLine(RewriteCwdLine(line, newCwd));
    }

    /// <summary>
    /// Replaces the top-level <c>cwd</c> string of one transcript line; anything that is not a
    /// well-formed JSON object with a string <c>cwd</c> passes through unchanged.
    /// </summary>
    private static string RewriteCwdLine(string rawLine, string newCwd)
    {
        if (!rawLine.Contains("\"cwd\"", StringComparison.Ordinal)) return rawLine;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(rawLine);
        }
        catch (JsonException)
        {
            return rawLine; // malformed / half-written line: keep it as-is, it is skipped on parse anyway
        }
        if (root is not JsonObject obj || obj["cwd"] is not JsonValue cwd || !cwd.TryGetValue<string>(out _))
            return rawLine;
        obj["cwd"] = JsonValue.Create(newCwd);
        return obj.ToJsonString();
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
public enum ImportOutcome
{
    /// <summary>Restored under its destination folder (transcripts rewritten when relocated).</summary>
    Imported,
    /// <summary>Destination file already exists on this machine; left untouched.</summary>
    AlreadyPresent,
    /// <summary>No working directory could be determined; nothing to restore.</summary>
    Unrestorable,
    /// <summary>Its source folder was offered in the mapping dialog but left unmapped.</summary>
    Unmapped,
}

/// <summary>One session restored (or skipped) during <see cref="SessionTransfer.Import"/>.</summary>
public sealed record ImportedSession(string SessionId, string WorkingDirectory, ImportOutcome Outcome)
{
    /// <summary>True only when the session was actually written to disk in this import.</summary>
    public bool Imported => Outcome == ImportOutcome.Imported;
}
