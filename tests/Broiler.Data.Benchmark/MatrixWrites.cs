namespace Broiler.Data.Benchmark;

using System.Data.Common;
using System.Diagnostics;
using static Broiler.Data.Benchmark.BenchmarkMatrix;

internal sealed partial class MatrixFixture
{
    internal IEnumerable<WriteCase> Writes(DbConnection db)
    {
        int[] counts = profile == "QUICK" ? [1,10] : [1,10,100,1_000,10_000];
        foreach (int count in counts.Where(n => n <= size))
        {
            var extra = Enumerable.Range(size + 1, count);
            yield return Transaction($"insert_{count}", count, tx => Insert(db, tx, extra), () =>
            {
                ValidateCount($"id>{size}", count);
                Execute($"DELETE FROM msg WHERE id>{size}", count);
            });
            yield return Transaction($"update_{count}", count, tx => Execute($"UPDATE msg SET rev=1 WHERE id<={count}", count, tx), () =>
            {
                ValidateCount("rev=1", count);
                Execute($"UPDATE msg SET rev=0 WHERE id<={count}", count);
            });
            yield return Transaction($"delete_{count}", count, tx => Execute($"DELETE FROM msg WHERE id<={count}", count, tx), () =>
            {
                ValidateCount($"id<={count}", 0);
                using var restore = db.BeginTransaction();
                Insert(db, restore, Enumerable.Range(1, count));
                restore.Commit();
            });
        }

        yield return Transaction("empty_transaction", 0, _ => { }, () => ValidateCount("rev=1", 0));
        yield return Transaction("rollback", 1, tx =>
        {
            Execute("UPDATE msg SET rev=1 WHERE id=1", 1, tx);
            ValidateCount("rev=1", 1, tx);
        }, () => ValidateCount("rev=1", 0), rollback: true);
        yield return new WriteCase("autocommit_update", 1, () => Time(() =>
        {
            Execute("UPDATE msg SET rev=1 WHERE id=1", 1);
            return 0;
        }), Reset);
        yield return new WriteCase("mixed_read_write", 2, () => Time(() =>
        {
            ValidateCount("id=1", 1);
            Execute("UPDATE msg SET rev=1 WHERE id=1", 1);
            return 0;
        }), Reset);

        WriteCase Transaction(string name, int operations, Action<DbTransaction> mutate, Action verify, bool rollback = false) =>
            new(name, operations, () => Time(() =>
            {
                using var tx = db.BeginTransaction();
                mutate(tx);
                long beforeCommit = Stopwatch.GetTimestamp();
                if (rollback) tx.Rollback();
                else tx.Commit();
                return Stopwatch.GetElapsedTime(beforeCommit).TotalMilliseconds;
            }), verify);

        Sample Time(Func<double> mutate)
        {
            long before = Footprint();
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            double commit = mutate();
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
            long after = Footprint();
            return new Sample(elapsed, 0, commit, bytes, after, after - before);
        }

        void Reset()
        {
            ValidateCount("rev=1", 1);
            Execute("UPDATE msg SET rev=0 WHERE id=1", 1);
        }

        void ValidateCount(string predicate, int count, DbTransaction? tx = null)
        {
            using var command = Command(db, $"SELECT id FROM msg WHERE {predicate}", tx);
            if (Consume(command).Count != count)
                throw new InvalidOperationException($"Incorrect visible count for {predicate}.");
        }

        void Execute(string sql, int affected, DbTransaction? tx = null)
        {
            using var command = Command(db, sql, tx);
            if (command.ExecuteNonQuery() != affected)
                throw new InvalidOperationException($"Wrong affected-row count for {sql}.");
        }
    }

    internal sealed record WriteCase(string Name, int Operations, Func<Sample> Run, Action Verify);
}
