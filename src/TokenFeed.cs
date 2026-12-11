using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UsageWidget
{
    /// <summary>
    /// Token throughput per account, read from the session logs the tools write as they work:
    /// Claude Code in &lt;config dir&gt;\projects\**\*.jsonl and Codex in &lt;home&gt;\sessions\**\*.jsonl.
    /// After a first pass over the last 24 hours it reads only the bytes appended since the last poll,
    /// so following a busy session costs almost nothing. It runs only while the token view is open.
    /// </summary>
    sealed class TokenFeed
    {
        public const int HistoryMinutes = 24 * 60;
        static readonly TimeSpan RescanEvery = TimeSpan.FromSeconds(30); // look for new log files
        static readonly TimeSpan ActiveFor = TimeSpan.FromMinutes(10);   // files checked on every poll
        static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        static readonly byte[] OutputTokens = Encoding.ASCII.GetBytes("\"output_tokens\"");
        static readonly byte[] AssistantType = Encoding.ASCII.GetBytes("\"type\":\"assistant\"");
        static readonly byte[] TokenCount = Encoding.ASCII.GetBytes("\"token_count\"");

        public static bool Supports(Provider provider) => provider == Provider.Claude || provider == Provider.Codex;

        sealed class LogFile
        {
            public long Offset;                  // bytes already read (always at a line start)
            public DateTime LastActive;          // when it last grew, or its write time
            public double CodexTotal = -1;       // Codex: running total of the last counted event
        }

        sealed class Track
        {
            public string Root;
            public Provider Provider;
            public readonly long[] Tokens = new long[HistoryMinutes]; // ring of per-minute sums
            public readonly long[] Minute = new long[HistoryMinutes]; // which minute each slot holds
            public readonly Dictionary<string, LogFile> Files = new Dictionary<string, LogFile>(StringComparer.OrdinalIgnoreCase);
            // Claude logs one request several times (once per content block): count each request once.
            public readonly Dictionary<ulong, long> Counted = new Dictionary<ulong, long>();
            public readonly Dictionary<ulong, long> CountedAt = new Dictionary<ulong, long>();
            public DateTime NextRescan = DateTime.MinValue;
            public volatile bool Ready;
        }

        public struct Series
        {
            public long[] Buckets;   // oldest first; the last one is the current (partial) bucket
            public long Total;       // sum of Buckets
            public long? Previous;   // total of the period before, when it's within the history
            public long LastFive;    // tokens in the last 5 minutes
            public bool Ready;       // false while the first pass is still reading
        }

        readonly object gate = new object();
        Dictionary<string, Track> tracks = new Dictionary<string, Track>();
        readonly byte[] buffer = new byte[256 * 1024];
        readonly MemoryStream partial = new MemoryStream();
        int working;

        /// <summary>Raised on a worker thread when new tokens arrive or the first pass finishes.</summary>
        public event Action Updated;

        /// <summary>Follows these accounts (Claude and Codex only) and forgets any others. UI thread.</summary>
        public void SetAccounts(IEnumerable<AccountState> accounts)
        {
            lock (gate)
            {
                var next = new Dictionary<string, Track>();
                foreach (AccountState a in accounts.Where(a => Supports(a.Provider)))
                {
                    if (!tracks.TryGetValue(a.Key, out Track track))
                        track = new Track
                        {
                            Provider = a.Provider,
                            Root = Path.Combine(a.Source.Location, a.Provider == Provider.Claude ? "projects" : "sessions"),
                        };
                    next[a.Key] = track;
                }
                tracks = next;
            }
        }

        /// <summary>Drops all history (the token view was closed).</summary>
        public void Clear()
        {
            lock (gate) tracks = new Dictionary<string, Track>();
        }

        /// <summary>Reads whatever the logs gained since the last poll, on a worker thread.</summary>
        public void Poll()
        {
            if (Interlocked.CompareExchange(ref working, 1, 0) != 0) return;
            List<Track> list;
            lock (gate) list = tracks.Values.ToList();
            Task.Run(() =>
            {
                bool changed = false, firstPass = false;
                try
                {
                    foreach (Track track in list)
                    {
                        firstPass |= !track.Ready;
                        try { changed |= PollTrack(track); }
                        catch { /* a log we can't read right now; try again next poll */ }
                        if (!track.Ready) { track.Ready = true; changed = true; }
                    }
                }
                finally
                {
                    if (firstPass) { partial.SetLength(0); partial.Capacity = 0; Native.TrimMemory(); }
                    Volatile.Write(ref working, 0);
                }
                if (changed) Updated?.Invoke();
            });
        }

        public Series Read(string key, int rangeMinutes, int bucketMinutes)
        {
            Track track;
            lock (gate) tracks.TryGetValue(key, out track);
            int count = Math.Max(1, rangeMinutes / bucketMinutes);
            var result = new Series { Buckets = new long[count], Ready = track?.Ready == true };
            if (track == null) return result;

            long now = MinuteOf(DateTime.UtcNow);
            long first = now - (long)count * bucketMinutes + 1;
            lock (track)
            {
                for (int k = 0; k < count; k++)
                    for (int m = 0; m < bucketMinutes; m++)
                        result.Buckets[k] += At(track, first + (long)k * bucketMinutes + m);
                for (long m = now - 4; m <= now; m++) result.LastFive += At(track, m);
                if ((long)count * bucketMinutes * 2 <= HistoryMinutes)
                {
                    long previous = 0;
                    for (long m = first - (long)count * bucketMinutes; m < first; m++) previous += At(track, m);
                    result.Previous = previous;
                }
            }
            result.Total = result.Buckets.Sum();
            return result;
        }

        static long At(Track track, long minute)
        {
            int i = (int)(minute % HistoryMinutes);
            return track.Minute[i] == minute ? track.Tokens[i] : 0;
        }

        static long MinuteOf(DateTime utc) => (long)Math.Floor((utc - Epoch).TotalMinutes);

        // ---- reading -------------------------------------------------------------------------

        bool PollTrack(Track track)
        {
            if (!Directory.Exists(track.Root)) return false; // nothing logged yet
            DateTime now = DateTime.UtcNow;
            bool rescan = now >= track.NextRescan, changed = false;

            if (rescan)
            {
                track.NextRescan = now + RescanEvery;
                DateTime since = now.AddMinutes(-HistoryMinutes - 5);
                foreach (FileInfo file in EnumerateLogs(track.Root))
                {
                    DateTime written = file.LastWriteTimeUtc;
                    if (written < since) continue;
                    if (!track.Files.TryGetValue(file.FullName, out LogFile log))
                        track.Files[file.FullName] = log = new LogFile();
                    if (written > log.LastActive) log.LastActive = written;
                }
                foreach (string stale in track.Files.Where(f => f.Value.LastActive < since).Select(f => f.Key).ToList())
                    track.Files.Remove(stale);

                long oldest = MinuteOf(now) - HistoryMinutes - 60;
                foreach (ulong id in track.CountedAt.Where(c => c.Value < oldest).Select(c => c.Key).ToList())
                {
                    track.Counted.Remove(id);
                    track.CountedAt.Remove(id);
                }
            }

            foreach (KeyValuePair<string, LogFile> entry in track.Files)
                if (rescan || now - entry.Value.LastActive < ActiveFor)
                    changed |= ReadNew(track, entry.Key, entry.Value, now);
            return changed;
        }

        static IEnumerable<FileInfo> EnumerateLogs(string root)
        {
            var pending = new Stack<DirectoryInfo>();
            pending.Push(new DirectoryInfo(root));
            while (pending.Count > 0)
            {
                DirectoryInfo dir = pending.Pop();
                FileSystemInfo[] entries;
                try { entries = dir.GetFileSystemInfos(); }
                catch { continue; } // vanished or no access
                foreach (FileSystemInfo entry in entries)
                {
                    if (entry is DirectoryInfo sub) { if ((sub.Attributes & FileAttributes.ReparsePoint) == 0) pending.Push(sub); }
                    else if (entry.Name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) yield return (FileInfo)entry;
                }
            }
        }

        /// <summary>Reads complete lines appended since the last read. A half-written last line waits for the next poll.</summary>
        bool ReadNew(Track track, string path, LogFile log, DateTime now)
        {
            bool added = false;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan))
            {
                long length = stream.Length; // from the open handle, so it's current even while the file is being written
                if (length < log.Offset) { log.Offset = 0; log.CodexTotal = -1; } // rewritten
                if (length == log.Offset) return false;
                log.LastActive = now;
                stream.Position = log.Offset;
                partial.SetLength(0);
                long position = log.Offset, consumed = log.Offset;
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    int start = 0;
                    while (true)
                    {
                        int newline = Array.IndexOf(buffer, (byte)'\n', start, read - start);
                        if (newline < 0) { partial.Write(buffer, start, read - start); break; }
                        if (partial.Length > 0)
                        {
                            partial.Write(buffer, start, newline - start);
                            added |= Line(track, log, partial.GetBuffer(), 0, (int)partial.Length);
                            partial.SetLength(0);
                        }
                        else added |= Line(track, log, buffer, start, newline - start);
                        start = newline + 1;
                    }
                    position += read;
                    consumed = position - partial.Length;
                }
                log.Offset = consumed;
            }
            return added;
        }

        bool Line(Track track, LogFile log, byte[] bytes, int start, int length)
        {
            if (track.Provider == Provider.Claude)
            {
                if (IndexOf(bytes, start, length, OutputTokens) < 0 || IndexOf(bytes, start, length, AssistantType) < 0) return false;
                object entry = TryParse(bytes, start, length);
                if (Json.Str(Json.Get(entry, "type")) != "assistant") return false;
                object usage = Json.Get(entry, "message", "usage");
                long tokens = Count(usage, "input_tokens") + Count(usage, "output_tokens")
                    + Count(usage, "cache_creation_input_tokens") + Count(usage, "cache_read_input_tokens");
                DateTime? at = Json.Time(Json.Get(entry, "timestamp"));
                if (tokens <= 0 || !at.HasValue) return false;

                string id = Json.Str(Json.Get(entry, "message", "id"));
                if (!string.IsNullOrEmpty(id))
                {
                    ulong hash = Hash(id + "|" + Json.Str(Json.Get(entry, "requestId")));
                    track.Counted.TryGetValue(hash, out long already);
                    if (tokens <= already) return false;
                    track.Counted[hash] = tokens;
                    track.CountedAt[hash] = MinuteOf(at.Value);
                    tokens -= already; // a later copy of the same request with a higher count adds only the difference
                }
                return Add(track, at.Value, tokens);
            }
            else
            {
                if (IndexOf(bytes, start, length, TokenCount) < 0) return false;
                object entry = TryParse(bytes, start, length);
                object info = Json.Get(entry, "payload", "info");
                if (Json.Str(Json.Get(entry, "payload", "type")) != "token_count" || info == null) return false;
                // Codex repeats the last count when only its rate limits change; count a request once.
                double total = Json.Num(Json.Get(info, "total_token_usage", "total_tokens")) ?? -1;
                if (total == log.CodexTotal) return false;
                log.CodexTotal = total;
                long tokens = Count(Json.Get(info, "last_token_usage"), "total_tokens");
                DateTime? at = Json.Time(Json.Get(entry, "timestamp"));
                return tokens > 0 && at.HasValue && Add(track, at.Value, tokens);
            }
        }

        static bool Add(Track track, DateTime at, long tokens)
        {
            long minute = MinuteOf(at), now = MinuteOf(DateTime.UtcNow);
            if (minute <= now - HistoryMinutes || minute > now + 1) return false;
            int i = (int)(minute % HistoryMinutes);
            lock (track)
            {
                if (track.Minute[i] != minute) { track.Minute[i] = minute; track.Tokens[i] = 0; }
                track.Tokens[i] += tokens;
            }
            return true;
        }

        static long Count(object node, string name) => (long)Math.Max(0, Json.Num(Json.Get(node, name)) ?? 0);

        static object TryParse(byte[] bytes, int start, int length)
        {
            try { return Json.Parse(Encoding.UTF8.GetString(bytes, start, length)); }
            catch { return null; } // a line cut short or not JSON
        }

        static int IndexOf(byte[] bytes, int start, int length, byte[] pattern)
        {
            int end = start + length - pattern.Length;
            byte first = pattern[0];
            for (int i = start; i <= end; i++)
            {
                if (bytes[i] != first) continue;
                int j = 1;
                while (j < pattern.Length && bytes[i + j] == pattern[j]) j++;
                if (j == pattern.Length) return i;
            }
            return -1;
        }

        static ulong Hash(string text)
        {
            ulong hash = 14695981039346656037UL; // FNV-1a
            foreach (char c in text) { hash ^= c; hash *= 1099511628211UL; }
            return hash;
        }
    }
}
