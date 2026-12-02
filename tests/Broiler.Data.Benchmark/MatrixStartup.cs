namespace Broiler.Data.Benchmark;

using System.Diagnostics;
using System.Text.Json;
using static Broiler.Data.Benchmark.BenchmarkMatrix;

internal sealed partial class MatrixFixture
{
    internal static int Startup(string engine, string file)
    {
        var fixture = new MatrixFixture(file, engine, 1, "QUICK");
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        using var db = fixture.Open();
        fixture.Seed(db);
        double init = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        start = Stopwatch.GetTimestamp();
        using var query = Command(db, "SELECT id, subject FROM msg WHERE id=1");
        Digest actual = Consume(query);
        double first = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Verify(actual, Expected([1], [0,4]), "startup query");
        using var process = Process.GetCurrentProcess();
        Console.WriteLine(JsonSerializer.Serialize(new StartupSample(init, first,
            GC.GetAllocatedBytesForCurrentThread() - allocated, process.PeakWorkingSet64), MatrixJson.Default.StartupSample));
        return 0;
    }
}

internal sealed record StartupSample(double InitializationMs, double FirstQueryMs, long AllocatedBytes, long PeakWorkingSet);
