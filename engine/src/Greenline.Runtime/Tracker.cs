using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace Greenline.Runtime
{
    /// <summary>
    /// Called by instrumented code. Records which coverage points each test executes.
    ///   Hit(id)          : injected before every sequence point (one "line" of code)
    ///   EnterTest(name)  : injected at the start of every test method
    ///
    /// Hits are APPENDED to $GREENLINE_HITS_DIR/hits-{pid}.txt as "testId\tid,id,id" lines:
    ///   - when a new test starts, every 100 ms, and at process exit.
    /// Appending goes to the OS file cache immediately, so nothing is lost if the
    /// test host is killed right after the last test (VSTest does that).
    /// </summary>
    public static class Tracker
    {
        private const int ChunkShift = 12;
        private const int ChunkSize = 1 << ChunkShift;

        // chunk byte values: 0 = not hit, 1 = hit (not written yet), 2 = hit and written
        private sealed class Bucket
        {
            public readonly string TestId;
            public readonly byte[]?[] Chunks;
            public volatile bool Dirty;

            public Bucket(string testId, int pointCount)
            {
                TestId = testId;
                Chunks = new byte[]?[(pointCount >> ChunkShift) + 1];
            }
        }

        private static readonly AsyncLocal<Bucket?> CurrentTest = new AsyncLocal<Bucket?>();
        private static readonly Dictionary<string, Bucket> Buckets = new Dictionary<string, Bucket>(StringComparer.Ordinal);
        private static readonly List<Bucket> AllBuckets = new List<Bucket>();
        private static readonly object Gate = new object();
        private static readonly object FlushGate = new object();
        private static readonly int PointCount;
        private static readonly string? HitsFile;
        private static readonly Bucket Global;
        private static volatile Bucket? _lastTest;
        private static volatile bool _dirty;
        private static Timer? _timer;

        static Tracker()
        {
            var dir = Environment.GetEnvironmentVariable("GREENLINE_HITS_DIR");
            int.TryParse(Environment.GetEnvironmentVariable("GREENLINE_POINT_COUNT"), out var count);
            PointCount = count > 0 ? count : 1 << 20;
            Global = new Bucket(string.Empty, PointCount);

            if (string.IsNullOrEmpty(dir)) return;

            try
            {
                Directory.CreateDirectory(dir);
                var pid = Process.GetCurrentProcess().Id;
                HitsFile = Path.Combine(dir, "hits-" + pid + ".txt");
                // Lets the engine know the tracker really loaded in the test host.
                File.WriteAllText(Path.Combine(dir, "loaded-" + pid + ".txt"), AppDomain.CurrentDomain.FriendlyName);
            }
            catch
            {
                HitsFile = null;
                return;
            }

            AppDomain.CurrentDomain.ProcessExit += (s, e) => Flush();
            _timer = new Timer(_ => Flush(), null, 100, 100);
        }

        public static void Hit(int id)
        {
            var bucket = CurrentTest.Value ?? _lastTest ?? Global;
            var chunks = bucket.Chunks;
            var index = id >> ChunkShift;
            if ((uint)index >= (uint)chunks.Length) return;

            var chunk = chunks[index];
            if (chunk == null)
            {
                var fresh = new byte[ChunkSize];
                chunk = Interlocked.CompareExchange(ref chunks[index], fresh, null) ?? fresh;
            }

            var slot = id & (ChunkSize - 1);
            if (chunk[slot] == 0)
            {
                chunk[slot] = 1;
                bucket.Dirty = true;
                _dirty = true;
            }
        }

        public static void EnterTest(string testId)
        {
            // Write what the previous test(s) collected before switching.
            if (_dirty) Flush();

            Bucket bucket;
            lock (Gate)
            {
                if (!Buckets.TryGetValue(testId, out var existing))
                {
                    existing = new Bucket(testId, PointCount);
                    Buckets.Add(testId, existing);
                    AllBuckets.Add(existing);
                }
                bucket = existing;
            }

            CurrentTest.Value = bucket;
            _lastTest = bucket;
        }

        private static void Flush()
        {
            if (HitsFile == null || !_dirty) return;

            lock (FlushGate)
            {
                try
                {
                    _dirty = false;
                    Bucket[] snapshot;
                    lock (Gate) snapshot = AllBuckets.ToArray();

                    var sb = new StringBuilder();
                    foreach (var bucket in snapshot)
                    {
                        if (!bucket.Dirty) continue;
                        bucket.Dirty = false;

                        var start = sb.Length;
                        sb.Append(bucket.TestId).Append('\t');
                        var any = false;
                        for (var c = 0; c < bucket.Chunks.Length; c++)
                        {
                            var chunk = bucket.Chunks[c];
                            if (chunk == null) continue;
                            for (var i = 0; i < chunk.Length; i++)
                            {
                                if (chunk[i] != 1) continue;
                                chunk[i] = 2;
                                if (any) sb.Append(',');
                                sb.Append((c << ChunkShift) + i);
                                any = true;
                            }
                        }

                        if (any) sb.Append('\n');
                        else sb.Length = start;
                    }

                    if (sb.Length == 0) return;

                    using (var stream = new FileStream(HitsFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                    using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                    {
                        writer.Write(sb.ToString());
                    }
                }
                catch
                {
                    // Never break the test run because of coverage.
                }
            }
        }
    }
}
