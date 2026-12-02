namespace Broiler.Data.Benchmark;

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Broiler.Data.File;
using File = System.IO.File;

internal static class RecoveryMatrix
{
    internal static int Run(string child, string output, string directory)
    {
        const int rows = 1_000;
        string original = Path.Combine(directory, "seed.db");
        using (var seed = new FileKeyValueStore(original, useJournal: true))
        {
            using var seedRows = seed.BeginTransaction();
            for (int i = 0; i < rows; i++) seedRows.Put($"row:{i}", [(byte)i]);
            seedRows.Put("first", [1]);
            seedRows.Put("old", [3]);
            seedRows.Commit();
        }
        using var export = new StreamWriter(new FileStream(output, FileMode.CreateNew, FileAccess.Write)) { AutoFlush = true };
        bool failed = false;
        foreach (var (stage, expected) in new (string, bool?)[]
        {
            ("BeforeAppend", false), ("PartialPayloadWritten", false), ("PartialCommitMarkerWritten", false),
            ("BeforeFlush", null), ("BeforePublish", true), ("AfterPublication", true)
        })
        {
            for (int i = 0; i < BenchmarkMatrix.Samples; i++)
            {
                string path = Path.Combine(directory, $"crash-{stage}-{i}.db");
                try
                {
                    File.Copy(original, path);
                    KillAt(child, path, stage);
                    WaitForHandles(path);
                    long before = new FileInfo(path).Length;
                    long start = Stopwatch.GetTimestamp();
                    long replayStart = 0;
                    double replayMs = 0;
                    using var recovered = new FileKeyValueStore(path, beforeSnapshotWrite: null, journalFault: stage =>
                    {
                        if (stage == JournalStage.ReplayStarted)
                            replayStart = Stopwatch.GetTimestamp();
                        else if (stage == JournalStage.ReplayFinished)
                            replayMs = Stopwatch.GetElapsedTime(replayStart).TotalMilliseconds;
                    });
                    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    bool committed = recovered.Get("first").AsSpan().SequenceEqual(new byte[] { 2 });
                    Verify(recovered, committed, expected);
                    long repaired = before - new FileInfo(path).Length;
                    recovered.Dispose();
                    start = Stopwatch.GetTimestamp();
                    using var repeated = new FileKeyValueStore(path);
                    double repeatMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    Verify(repeated, committed, committed);
                    Write(stage, i, "passed", ms, repeatMs, repaired, committed, null, replayMs, rows + 2 + (committed ? 2 : 0));
                }
                catch (Exception ex)
                {
                    failed = true;
                    Write(stage, i, "failed", null, null, null, null, ex.Message);
                }
                finally
                {
                    File.Delete(path);
                    File.Delete(path + ".lock");
                }
            }
        }
        byte[] corrupt = File.ReadAllBytes(original);
        corrupt[^5] ^= 0x80;
        string corruptPath = Path.Combine(directory, "bad-checksum.db");
        File.WriteAllBytes(corruptPath, corrupt);
        for (int i = 0; i < BenchmarkMatrix.Samples; i++)
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                using var shouldReject = new FileKeyValueStore(corruptPath);
                failed = true;
                Write("InvalidChecksum", i, "failed", null, null, null, null, "Corruption was accepted.");
            }
            catch (InvalidDataException ex)
            {
                double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (!File.ReadAllBytes(corruptPath).AsSpan().SequenceEqual(corrupt))
                    throw new InvalidOperationException("Recovery modified a corrupted file.", ex);
                Write("InvalidChecksum", i, "expected-rejection", elapsed, null, 0, null, ex.Message);
            }
        }
        return failed ? 1 : 0;

        void Write(string stage, int trial, string status, double? ms, double? repeatMs, long? repaired, bool? committed,
            string? error, double? replayMs = null, int? replayOperations = null) =>
            export.WriteLine(JsonSerializer.Serialize(new RecoverySample(stage, trial, status, ms, repeatMs,
                repaired, committed, error, replayMs, replayOperations), MatrixJson.Default.RecoverySample));

        static void Verify(FileKeyValueStore store, bool committed, bool? expected)
        {
            if ((expected.HasValue && expected.Value != committed) || store.Get("first")[0] != (committed ? 2 : 1)
                || store.Contains("old") == committed || store.Count != rows + (committed ? 1 : 2))
                throw new InvalidOperationException("Recovered transaction prefix is incorrect.");
            for (int i = 0; i < rows; i++)
                if (store.Get($"row:{i}")[0] != (byte)i)
                    throw new InvalidOperationException("Recovered base row differs.");
        }
    }

    private static void KillAt(string child, string path, string stage)
    {
        var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardInput = true };
        info.ArgumentList.Add(child);
        info.ArgumentList.Add(path);
        info.ArgumentList.Add("journal-" + stage);
        using var process = Process.Start(info) ?? throw new IOException("Could not start crash child.");
        try
        {
            if (process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult() != stage)
                throw new InvalidOperationException("Crash child missed the requested boundary.");
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            if (!process.WaitForExit(10_000)) throw new IOException("Crash child did not exit.");
        }
    }

    private static void WaitForHandles(string path)
    {
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                using var owner = File.Open(path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
                return;
            }
            catch (IOException error) when (OperatingSystem.IsWindows() && (error.HResult & 0xFFFF) == 32 &&
                Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(3))
            {
                Thread.Sleep(20);
            }
        }
    }
}

internal sealed record RecoverySample(string Stage, int Trial, string Status, double? ReopenMilliseconds,
    double? RepeatMilliseconds, long? RepairedBytes, bool? Committed, string? Error,
    double? ReplayMilliseconds, int? ReplayOperations);
