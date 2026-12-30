using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace WinBar
{
    /// <summary>Search syntax, grouping, filters and ranking shared by typing and launch history.</summary>
    internal static partial class LaunchSearch
    {
        internal const string AppsFolder = @"shell:AppsFolder\";

        /// <param name="Disk">Found by the whole-disk search (shows its drive letter on the tile).</param>
        internal sealed record Item(string Name, string Path, bool Disk = false, bool? Folder = null, Action? Run = null, string Glyph = "", bool GroupReference = false);

        /// <summary>A watcher knows which path changed. A manual refresh invalidates the whole cache.</summary>
        internal static void ForgetExists(string? path = null)
        {
            if (path == null) { ExistsCache.Clear(); Outstanding.Clear(); }
            else { ExistsCache.Remove(path); Outstanding.Remove(path); }
        }

        // Every render asks whether each grouped item still exists; hitting the disk for all of them on
        // each keystroke stalls typing (worse when a drive is asleep), so answers are kept for a while.
        private static readonly Dictionary<string, (bool File, bool Folder, long At)> ExistsCache = new(StringComparer.OrdinalIgnoreCase);
        private const long ExistsTtlMs = 15_000;

        internal static bool Exists(string path)
        {
            if (IsShellItem(path)) return true;
            var hit = FileKind(path);
            return hit.File || hit.Folder;
        }

        private static (bool File, bool Folder, long At) FileKind(string path, bool defer = false)
        {
            long now = Environment.TickCount64;
            if (ExistsCache.TryGetValue(path, out var hit))
            {
                if (now - hit.At >= ExistsTtlMs) Recheck(path, hit);
                return hit;
            }
            if (ExistsCache.Count > 4096) ForgetExists();
            if (defer)
            {
                if (Outstanding.Count < 128) Recheck(path, default, searchOnly: true);
                return default;
            }
            Outstanding.Remove(path);
            return ExistsCache[path] = Probe(path);
        }

        internal static bool VisiblePath(string path, bool defer)
        {
            if (!defer || IsShellItem(path)) return Exists(path);
            var hit = FileKind(path, defer: true);
            return hit.File || hit.Folder;
        }

        internal static void RememberFile(FileSystemInfo entry)
        {
            Outstanding.Remove(entry.FullName);
            ExistsCache[entry.FullName] = (entry is FileInfo, entry is DirectoryInfo, Environment.TickCount64);
        }

        internal static List<Item> Match(string q, IEnumerable<Item> known, IEnumerable<Item> disk, bool defer = false)
        {
            // Apps and grouped items first, then whole-disk hits from Everything. A drive prefix or a
            // --fold / --doc suffix narrows the search to files, so the app list is skipped then.
            var query = ParseQuery(q);
            var (text, drive, kind) = query;
            var local = drive != null || kind != null ? new List<Item>() :
                known
                // Also match packaged apps by identifier when their display name differs.
                .Select(i => (Item: i, Rank: Rank(i.Name, text) is >= 0 and var r ? r
                    : i.Path.StartsWith(AppsFolder, StringComparison.OrdinalIgnoreCase) && i.Path.Contains(text, StringComparison.OrdinalIgnoreCase) ? 3 : -1))
                .Where(r => r.Rank >= 0 && (!r.Item.GroupReference || VisiblePath(r.Item.Path, defer)))
                .GroupBy(r => r.Item.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
                .OrderBy(r => r.Rank).ThenByDescending(r => SearchMemory.Frecency(r.Item.Path))
                .Select(r => r.Item).ToList();
            // What was opened before after typing these words comes first, straight from memory
            // (so without waiting for Everything), if it still exists and fits a drive/kind filter.
            var byPath = local.ToDictionary(i => i.Path, StringComparer.OrdinalIgnoreCase);
            var remembered = SearchHistory(query, defer)
                .Select(m => byPath.TryGetValue(m.Path, out var i) ? i : new Item(m.Name, m.Path, Disk: !IsShellItem(m.Path)));
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return remembered.Concat(local).Concat(disk).Where(i => seen.Add(i.Path)).ToList();
        }

        private const string DocExt =
            "doc;docx;pdf;txt;md;rtf;odt;wps;xls;xlsx;csv;et;ods;ppt;pptx;dps;odp;tex;epub;caj;chm";

        /// <summary>
        /// "d: report --doc" → text "report", drive 'D', kind "doc". The drive prefix limits the search to one
        /// disk; --fold keeps only folders and --doc only documents.
        /// </summary>
        internal static (string Text, char? Drive, string? Kind) ParseQuery(string q)
        {
            q = q.Trim();
            char? drive = null;
            string? kind = null;
            var m = System.Text.RegularExpressions.Regex.Match(q, @"^([A-Za-z]):(?:\s+|$)");
            if (m.Success) { drive = char.ToUpperInvariant(m.Groups[1].Value[0]); q = q[m.Length..]; }
            m = System.Text.RegularExpressions.Regex.Match(q, @"(?:^|\s)--(fold|folder|doc)\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success) { kind = m.Groups[1].Value.ToLowerInvariant() == "doc" ? "doc" : "fold"; q = q[..m.Index]; }
            return (q.Trim(), drive, kind);
        }

        /// <summary>
        /// How well a name matches: 0 starts with the text, 1 pinyin initials start with it ("wx" → 微信),
        /// 2 contains it, 3 initials contain it, 4/5 abbreviation ("ppt" → PowerPoint), -1 no match.
        /// </summary>
        private static int Rank(string name, string text)
        {
            if (name.StartsWith(text, StringComparison.OrdinalIgnoreCase)) return 0;
            bool contains = name.Contains(text, StringComparison.OrdinalIgnoreCase);
            if (Pinyin.Matches(name, text, out bool atStart)) return atStart ? 1 : contains ? 2 : 3;
            if (contains) return 2;
            return Abbreviates(name, text);
        }

        /// <summary>
        /// "ppt" → PowerPoint, "vsc" → Visual Studio Code: the letters appear in order, the first at the
        /// start of a word and at least two at word starts. 4 when every letter sits in a word whose start
        /// was typed (PowerPoint), 5 when some are scattered (PotPlayer 64 bit). Only for the app list.
        /// </summary>
        internal static int Abbreviates(string name, string text)
        {
            if (text.Length < 2 || !text.All(char.IsAsciiLetterOrDigit)) return -1;
            static bool WordStart(string n, int i) =>
                i == 0 || !char.IsLetterOrDigit(n[i - 1])
                || (char.IsUpper(n[i]) && char.IsLower(n[i - 1]))
                || (char.IsLetter(n[i]) != char.IsLetter(n[i - 1]));
            int t = 0, starts = 0;
            bool wordMatched = false, loose = false;
            for (int i = 0; i < name.Length && t < text.Length; i++)
            {
                bool start = WordStart(name, i);
                if (start) wordMatched = false;
                if (char.ToLowerInvariant(name[i]) != char.ToLowerInvariant(text[t])) continue;
                if (t == 0 && !start) continue;
                if (start) { starts++; wordMatched = true; }
                else if (!wordMatched) loose = true;   // a letter inside a word whose start wasn't typed
                t++;
            }
            return t == text.Length && starts >= 2 ? (loose ? 5 : 4) : -1;
        }

        internal static bool IsShellItem(string path) =>
            path.StartsWith("::") || path.StartsWith(AppsFolder, StringComparison.OrdinalIgnoreCase);

        internal static List<(string Path, string Name)> SearchHistory((string Text, char? Drive, string? Kind) query, bool defer = false) =>
            SearchMemory.ForQuery(query.Text, 8, path => FitsFilter(path, query.Drive, query.Kind, defer) && VisiblePath(path, defer));

        /// <summary>Whether a remembered item fits a "d:" drive prefix or a --fold / --doc suffix.</summary>
        private static bool FitsFilter(string path, char? drive, string? kind, bool defer = false)
        {
            if (drive != null && !path.StartsWith(drive + ":", StringComparison.OrdinalIgnoreCase)) return false;
            if (kind == "fold") return !IsShellItem(path) && FileKind(path, defer).Folder;
            if (kind == "doc") return !IsShellItem(path) && DocumentExtensions.Contains(System.IO.Path.GetExtension(path)) && FileKind(path, defer).File;
            return true;
        }

        private static readonly HashSet<string> DocumentExtensions = new(
            DocExt.Split(';').Select(ext => "." + ext), StringComparer.OrdinalIgnoreCase);

        /// <summary>The same query in Everything's syntax.</summary>
        internal static string ToEverything(string q)
        {
            var (text, drive, kind) = ParseQuery(q);
            var parts = new List<string>();
            if (drive != null) parts.Add($"{drive}:\\");
            if (kind == "fold") parts.Add("folder:");
            else if (kind == "doc") parts.Add("file: ext:" + DocExt);
            if (text.Length > 0) parts.Add(text);
            // Deleted files wait in each drive's recycle bin, where Everything still finds them.
            parts.Add(@"!\$recycle.bin\");
            return string.Join(" ", parts);
        }

        private static readonly string[] AppExt = { ".exe", ".lnk", ".url", ".appref-ms" };

        /// <summary>
        /// Everything returns hits in path order, which put every C: result first. Rank by how well the
        /// name matches instead (exact, prefix, word start, anywhere), then programs and folders before
        /// other files, so results from all drives mix by relevance.
        /// </summary>
        internal static int Relevance(Item item, string text)
        {
            string name = item.Name, stem = System.IO.Path.GetFileNameWithoutExtension(name);
            int match = text.Length == 0 ? 0
                : stem.Equals(text, StringComparison.OrdinalIgnoreCase) || name.Equals(text, StringComparison.OrdinalIgnoreCase) ? 0
                : name.StartsWith(text, StringComparison.OrdinalIgnoreCase) ? 1
                : System.Text.RegularExpressions.Regex.IsMatch(name, @"(^|[\s_\-.\[\(（【])" + System.Text.RegularExpressions.Regex.Escape(text),
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? 2
                : 3;
            string ext = System.IO.Path.GetExtension(name);
            int kind = AppExt.Contains(ext, StringComparer.OrdinalIgnoreCase) ? 0 : (item.Folder ?? Directory.Exists(item.Path)) ? 1 : 2;
            return match * 3 + kind;
        }

    }
}
