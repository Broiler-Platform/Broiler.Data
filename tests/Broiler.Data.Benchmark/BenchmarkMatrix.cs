namespace Broiler.Data.Benchmark;

using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Broiler.Data.AdoNet;
using Microsoft.Data.Sqlite;

internal static class BenchmarkMatrix
{
    internal const int Seed = 1729;
    internal const int Samples = 7;

    public static int Run(string[] args)
    {
        if (args is not [string output, string workspace, string profile, string engine])
            throw new ArgumentException("Expected --matrix OUTPUT WORKSPACE QUICK|STANDARD|EXTENDED|FULL ENGINE.");

        int[] sizes = profile switch
        {
            "QUICK" => [100, 1_000],
            "STANDARD" => [1_000, 10_000, 100_000],
            "EXTENDED" => [100_000, 1_000_000],
            "FULL" => [100, 1_000, 10_000, 100_000, 1_000_000],
            _ => throw new ArgumentException("Invalid profile.")
        };

        if (engine is not ("journal" or "snapshot" or "sqlite-wal" or "sqlite-delete"))
            throw new ArgumentException("Invalid engine.");

        Directory.CreateDirectory(workspace);
        using var export = new StreamWriter(new FileStream(output, FileMode.CreateNew, FileAccess.Write)) { AutoFlush = true };
        bool sqlite = engine.StartsWith("sqlite", StringComparison.Ordinal);
        string? sqliteVersion = null;
        string? sqliteCompileOptions = null;
        if (sqlite)
        {
            using var probe = new SqliteConnection("Data Source=:memory:;Pooling=false");
            probe.Open();
            sqliteVersion = (string)Command(probe, "SELECT sqlite_version()").ExecuteScalar()!;
            using var command = Command(probe, "PRAGMA compile_options");
            using var reader = command.ExecuteReader();
            var options = new List<string>();
            while (reader.Read()) options.Add(reader.GetString(0));
            sqliteCompileOptions = string.Join(",", options);
        }

        string path = Path.Combine(workspace, "matrix.db");
        string runtime = RuntimeFeature.IsDynamicCodeSupported ? "JIT" : "AOT";
        bool failed = false;
        foreach (int size in sizes)
        {
            try
            {
                var fixture = new MatrixFixture(path, engine, size, profile);
                using (DbConnection connection = fixture.Open())
                {
                    Measure("setup", size, 1, () => fixture.Seed(connection), measured: 1);
                    fixture.VerifyBase(connection);
                    foreach (var query in fixture.Queries(connection))
                    {
                        if (query.NativeCount && !sqlite)
                        {
                            Write(query.Name, size, 0, "unsupported", null, "Broiler SQL has no COUNT aggregate.");
                            continue;
                        }
                        Measure(query.Name, size, 1, query.Run);
                    }

                    foreach (var write in fixture.Writes(connection))
                        Measure(write.Name, size, write.Operations, write.Run, write.Verify);
                    fixture.VerifyBase(connection);
                }

                Measure("reopen", size, 1, () =>
                {
                    using var reopened = fixture.Open();
                    return new Sample(0, 0, 0, 0, 0, 0);
                });
                using var recovered = fixture.Open();
                fixture.VerifyBase(recovered);
                Write("persisted_state", size, 0, "passed", null, null);
            }
            catch (Exception ex)
            {
                failed = true;
                Write("dataset", size, 0, "failed", null, ex.ToString());
            }
            finally
            {
                foreach (string file in Directory.EnumerateFiles(workspace, "matrix.db*"))
                    System.IO.File.Delete(file);
            }
        }

        return failed ? 1 : 0;

        void Measure(string name, int rows, int operations, Func<Sample> action, Action? verify = null, int measured = Samples)
        {
            try
            {
                var results = new List<Sample>(measured);
                for (int i = measured == 1 ? 0 : -1; i < measured; i++)
                {
                    long allocated = GC.GetAllocatedBytesForCurrentThread();
                    long start = Stopwatch.GetTimestamp();
                    Sample sample = action();
                    sample = sample with
                    {
                        Milliseconds = sample.Milliseconds == 0 ? Stopwatch.GetElapsedTime(start).TotalMilliseconds : sample.Milliseconds,
                        AllocatedBytes = sample.AllocatedBytes == 0 ? GC.GetAllocatedBytesForCurrentThread() - allocated : sample.AllocatedBytes
                    };
                    verify?.Invoke();
                    if (i >= 0) results.Add(sample);
                }
                Write(name, rows, operations, "passed", results.ToArray(), null);
            }
            catch (Exception ex)
            {
                failed = true;
                Write(name, rows, operations, "failed", null, ex.ToString());
                throw new InvalidOperationException($"Workload {name} failed. Later cases at {rows} rows were not run.", ex);
            }
        }

        void Write(string name, int rows, int operations, string status, Sample[]? results, string? reason)
        {
            using var process = Process.GetCurrentProcess();
            export.WriteLine(JsonSerializer.Serialize(new Result(profile, engine, runtime, name, rows, operations, status,
                reason, results, process.PeakWorkingSet64, RuntimeInformation.FrameworkDescription, RuntimeInformation.OSDescription,
                RuntimeInformation.ProcessArchitecture.ToString(), workspace, Seed, sqliteVersion, sqliteCompileOptions,
                Environment.ProcessorCount, GCSettingsText(), Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),
                Environment.GetEnvironmentVariable("DOTNET_TieredPGO")), MatrixJson.Default.Result));
        }
    }

    private static string GCSettingsText() => $"server={System.Runtime.GCSettings.IsServerGC}";

    internal static DbCommand Command(DbConnection conn, string sql, DbTransaction? transaction = null)
    {
        DbCommand command = conn.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return command;
    }

    internal static void Add(DbCommand command, string name, object value)
    {
        DbParameter parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}

internal readonly record struct Sample(double Milliseconds, double ExecuteMilliseconds, double CommitMilliseconds,
    long AllocatedBytes, long FootprintBytes, long FileGrowthBytes, int? ResultRows = null, string? Checksum = null);

internal sealed record Result(string Profile, string Engine, string Runtime, string Operation, int Rows, int Operations,
    string Status, string? Reason, Sample[]? Samples, long PeakWorkingSet, string Framework, string Os, string Architecture,
    string Workspace, int Seed, string? SqliteVersion, string? SqliteCompileOptions, int LogicalProcessors, string Gc,
    string? TieredCompilation, string? TieredPgo);

[JsonSerializable(typeof(Result))]
[JsonSerializable(typeof(RecoverySample))]
[JsonSerializable(typeof(StartupSample))]
internal partial class MatrixJson : JsonSerializerContext;
