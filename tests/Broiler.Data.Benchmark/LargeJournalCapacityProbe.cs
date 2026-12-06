namespace Broiler.Data.Benchmark;

using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Broiler.Data.File;

internal static class LargeJournalCapacityProbe
{
    internal static int Run(int count)
    {
        const long quota = 16L * 1024 * 1024 * 1024;
        const int blockSize = 16 * 1024 * 1024;
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, 1022);
        long needed = 2L * count * (blockSize + 1024) + 1024L * 1024 * 1024;
        string temp = Path.GetTempPath();
        if (new DriveInfo(Path.GetPathRoot(temp)!).AvailableFreeSpace < needed)
            throw new IOException($"The capacity probe requires at least {needed} free bytes on the temporary volume.");
        var root = Directory.CreateTempSubdirectory("broiler-large-capacity-");
        Console.WriteLine(root.FullName);
        try
        {
            string path = Path.Combine(root.FullName, "mail.bdb");
            string backup = Path.Combine(root.FullName, "backup.bdb");
            byte[] body = new byte[blockSize];
            new Random(1729).NextBytes(body);
            byte[][] expected = new byte[count][];
            var timer = Stopwatch.StartNew();
            using (var store = new FileKeyValueStore(path, useJournal: true, useLargeJournal: true))
            {
                store.MaximumFileBytes = quota;
                for (int i = 0; i < count; i++)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(body, i);
                    expected[i] = SHA256.HashData(body);
                    store.Put(Key(i), body);
                    if ((i + 1) % 128 == 0) Console.WriteLine($"written={i + 1}");
                }

                long length = new FileInfo(path).Length;
                Console.WriteLine($"committed_bytes={length} import_ms={timer.Elapsed.TotalMilliseconds:F2}");
                store.MaximumFileBytes = length;
                try
                {
                    store.Put("over-quota", body);
                    throw new InvalidDataException("A write exceeded the quota.");
                }
                catch (IOException) { }
                if (new FileInfo(path).Length != length || store.Contains("over-quota"))
                    throw new InvalidDataException("A rejected write changed the store.");
            }

            timer.Restart();
            using (var reopened = new FileKeyValueStore(path))
            {
                Console.WriteLine($"replay_ms={timer.Elapsed.TotalMilliseconds:F2}");
                Verify(reopened, [0, count / 2, count - 1]);
                timer.Restart();
                if (!reopened.Checkpoint(maximumTemporaryBytes: quota))
                    throw new InvalidDataException("Expected a checkpoint.");
                Console.WriteLine($"checkpoint_ms={timer.Elapsed.TotalMilliseconds:F2} checkpoint_bytes={new FileInfo(path).Length}");
                Verify(reopened, [0, count / 2, count - 1]);
                timer.Restart();
                reopened.ExportSnapshot(backup, quota);
                Console.WriteLine($"export_ms={timer.Elapsed.TotalMilliseconds:F2}");
            }

            timer.Restart();
            using var restored = new FileKeyValueStore(backup);
            if (restored.Count != count) throw new InvalidDataException("Backup row count differs.");
            Verify(restored, Enumerable.Range(0, count));
            using var process = Process.GetCurrentProcess();
            Console.WriteLine($"restore_verify_ms={timer.Elapsed.TotalMilliseconds:F2} records={count} peak_bytes={process.PeakWorkingSet64}");

            void Verify(FileKeyValueStore store, IEnumerable<int> ids)
            {
                foreach (int i in ids)
                {
                    if (!SHA256.HashData(store.Get(Key(i))).AsSpan().SequenceEqual(expected[i]))
                        throw new InvalidDataException($"Value {i} differs.");
                }
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }

        return 0;
    }

    private static string Key(int id) => $"message/{id}";
}
