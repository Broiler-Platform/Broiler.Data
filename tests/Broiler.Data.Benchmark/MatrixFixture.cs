namespace Broiler.Data.Benchmark;

using System.Data.Common;
using System.Diagnostics;
using Broiler.Data.AdoNet;
using Microsoft.Data.Sqlite;
using static Broiler.Data.Benchmark.BenchmarkMatrix;

internal sealed partial class MatrixFixture(string path, string engine, int size, string profile)
{
    private bool IsSqlite => engine.StartsWith("sqlite", StringComparison.Ordinal);

    internal DbConnection Open()
    {
        DbConnection connection = IsSqlite
            ? new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ConnectionString)
            : new BroilerConnection(new BroilerConnectionStringBuilder { DataSource = path, UseJournal = engine == "journal" }.ConnectionString);
        try
        {
            connection.Open();
            if (IsSqlite)
            {
                string mode = engine == "sqlite-wal" ? "wal" : "delete";
                using var journal = Command(connection, $"PRAGMA journal_mode={mode}");
                if (!StringComparer.OrdinalIgnoreCase.Equals(journal.ExecuteScalar(), mode))
                    throw new InvalidOperationException("SQLite rejected the requested journal mode.");
                using var synchronous = Command(connection, "PRAGMA synchronous=FULL");
                synchronous.ExecuteNonQuery();
                using var verify = Command(connection, "PRAGMA synchronous");
                if (Convert.ToInt32(verify.ExecuteScalar()) != 2)
                    throw new InvalidOperationException("SQLite rejected synchronous=FULL.");
            }
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal Sample Seed(DbConnection connection)
    {
        using (var ddl = Command(connection, "CREATE TABLE msg (id INTEGER NOT NULL, rkey INTEGER NOT NULL, bucket INTEGER NOT NULL, stamp INTEGER NOT NULL, subject TEXT NOT NULL, note TEXT, body BLOB, rev INTEGER NOT NULL); CREATE INDEX by_id ON msg (id); CREATE INDEX by_rkey ON msg (rkey); CREATE INDEX by_bucket ON msg (bucket);"))
        {
            ddl.ExecuteNonQuery();
        }
        var ids = Enumerable.Range(1, size).ToArray();
        if (size >= 10_000) new Random(BenchmarkMatrix.Seed).Shuffle(ids.AsSpan());
        int chunkSize = Math.Min(10_000, size);
        foreach (int[] chunk in ids.Chunk(chunkSize))
        {
            using var tx = connection.BeginTransaction();
            Insert(connection, tx, chunk);
            tx.Commit();
        }
        return new Sample(0, 0, 0, 0, Footprint(), 0);
    }

    private static long RandomKey(int id) => ((long)id * 48271 + BenchmarkMatrix.Seed) % 2147483647;

    private static object[] Row(int id) =>
    [
        (long)id, RandomKey(id), (long)(id % 64), (long)id * 60,
        $"message {id:D8} from sender{id % 128}@example.test",
        id % 5 == 0 ? DBNull.Value : new string((char)('a' + id % 26), id % 11 == 0 ? 256 : 16),
        id % 10 == 0 ? Body(id) : DBNull.Value, 0L
    ];

    private static byte[] Body(int id)
    {
        var bytes = new byte[128 << ((id / 10) % 5)];
        Array.Fill(bytes, (byte)(id % 251));
        return bytes;
    }

    private static void Insert(DbConnection db, DbTransaction? tx, IEnumerable<int> ids)
    {
        using var command = Command(db, "INSERT INTO msg VALUES (@id,@key,@bucket,@stamp,@subject,@note,@body,@rev)", tx);
        foreach (string parameter in new[] { "@id", "@key", "@bucket", "@stamp", "@subject", "@note", "@body", "@rev" })
            Add(command, parameter, DBNull.Value);
        command.Prepare();
        foreach (int id in ids)
        {
            object[] row = Row(id);
            for (int i = 0; i < row.Length; i++) command.Parameters[i].Value = row[i];
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("Insert did not affect one row.");
        }
    }

    internal void VerifyBase(DbConnection db)
    {
        using var query = Command(db, "SELECT * FROM msg");
        Verify(Consume(query), Expected(Enumerable.Range(1, size), [0,1,2,3,4,5,6,7]), "full fixture");
    }

    internal IEnumerable<QueryCase> Queries(DbConnection db)
    {
        int midpoint = size / 2;
        int top = Math.Min(32, size);
        var all = Enumerable.Range(1, size);
        var shapes = new[]
        {
            new Shape("indexed_id_prepared", "SELECT id, subject FROM msg WHERE id=@v", [midpoint], [0,4], [midpoint]),
            new Shape("indexed_id_new_command", "SELECT id, subject FROM msg WHERE id=@v", [midpoint], [0,4], [midpoint], PrepareEach: true),
            new Shape("random_key", "SELECT id, subject FROM msg WHERE rkey=@v", [RandomKey(midpoint)], [0,4], [midpoint]),
            new Shape("secondary_equality", "SELECT id, bucket FROM msg WHERE bucket=@v", [5L], [0,2], all.Where(id => id % 64 == 5)),
            new Shape("secondary_range", "SELECT id, bucket FROM msg WHERE bucket>=@v", [61L], [0,2], all.Where(id => id % 64 >= 61)),
            new Shape("combined_range", "SELECT id FROM msg WHERE bucket>=@v AND bucket<=@hi", [7L,9L], [0], all.Where(id => id % 64 is >= 7 and <= 9)),
            new Shape("multi_filter", "SELECT id, subject FROM msg WHERE bucket=@v AND stamp>=@hi", [5L,midpoint * 60L], [0,4], all.Where(id => id % 64 == 5 && id >= midpoint)),
            new Shape("projection_scan", "SELECT id, subject FROM msg", [], [0,4], all),
            new Shape("select_all", "SELECT * FROM msg", [], [0,1,2,3,4,5,6,7], all),
            new Shape("sort_date", "SELECT id, stamp FROM msg ORDER BY stamp DESC", [], [0,3], all.Reverse(), Ordered: true),
            new Shape("sort_limit", "SELECT id, stamp FROM msg ORDER BY stamp DESC LIMIT 32", [], [0,3], all.Reverse().Take(top), Ordered: true),
            new Shape("limit_offset", "SELECT id, stamp FROM msg ORDER BY stamp DESC LIMIT 32 OFFSET 17", [], [0,3], all.Reverse().Skip(17).Take(top), Ordered: true),
            new Shape("count_native", "SELECT COUNT(*) FROM msg", [], [], all, NativeCount: true),
            new Shape("count_filtered_native", "SELECT COUNT(*) FROM msg WHERE bucket=@v", [5L], [], all.Where(id => id % 64 == 5), NativeCount: true)
        };
        foreach (Shape shape in shapes)
        {
            if (shape.NativeCount && !IsSqlite)
            {
                yield return new QueryCase(shape.Name, true, () => throw new NotSupportedException());
                continue;
            }

            Digest expected = shape.NativeCount ? default : Expected(shape.Ids, shape.Columns);
            int expectedCount = shape.NativeCount ? shape.Ids.Count() : expected.Count;
            DbCommand Prepare()
            {
                DbCommand command = Command(db, shape.Sql);
                for (int i = 0; i < shape.Arguments.Length; i++)
                    Add(command, i == 0 ? "@v" : "@hi", shape.Arguments[i]);
                command.Prepare();
                return command;
            }

            using var prepared = shape.PrepareEach ? null : Prepare();
            yield return new QueryCase(shape.Name, shape.NativeCount, () =>
            {
                long alloc = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                using var newCommand = shape.PrepareEach ? Prepare() : null;
                using var reader = (newCommand ?? prepared!).ExecuteReader();
                double execute = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Digest actual = Read(reader);
                double total = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                long bytes = GC.GetAllocatedBytesForCurrentThread() - alloc;
                if (shape.NativeCount)
                {
                    if (actual.Count != 1 || actual.First != expectedCount)
                        throw new InvalidOperationException("Native aggregate returned an incorrect count.");
                }
                else Verify(actual, expected, shape.Name, shape.Ordered);
                return new Sample(total, execute, 0, bytes, 0, 0, shape.NativeCount ? (int)actual.First : actual.Count,
                    shape.NativeCount ? null : $"{actual.Sum:X16}:{actual.Xor:X16}");
            });
        }
    }

    private static Digest Consume(DbCommand command)
    {
        using var reader = command.ExecuteReader();
        return Read(reader);
    }

    private static Digest Read(DbDataReader reader)
    {
        Digest digest = default;
        while (reader.Read())
        {
            ulong hash = 14695981039346656037;
            for (int i = 0; i < reader.FieldCount; i++) hash = AppendValue(hash, reader.GetValue(i));
            if (digest.Count == 0 && reader.GetValue(0) is long id) digest.First = id;
            digest.Add(hash);
        }
        return digest;
    }

    private static Digest Expected(IEnumerable<int> ids, int[] columns)
    {
        Digest digest = default;
        foreach (int id in ids)
        {
            object[] row = Row(id);
            ulong hash = 14695981039346656037;
            foreach (int index in columns) hash = AppendValue(hash, row[index]);
            digest.Add(hash);
        }
        return digest;
    }

    private static ulong AppendValue(ulong hash, object value)
    {
        if (value is long number) return (hash ^ (ulong)number) * 1099511628211;
        if (value is string text) foreach (char c in text) hash = (hash ^ c) * 1099511628211;
        if (value is byte[] data) foreach (byte b in data) hash = (hash ^ b) * 1099511628211;
        return (hash ^ (value == DBNull.Value ? 17UL : 31UL)) * 1099511628211;
    }

    private static void Verify(Digest actual, Digest expected, string name, bool ordered = false)
    {
        if (actual.Count != expected.Count || actual.Sum != expected.Sum || actual.Xor != expected.Xor ||
            (ordered && actual.Sequence != expected.Sequence))
            throw new InvalidOperationException($"Unexpected row count, values or order for {name}. Expected {expected.Count}, got {actual.Count}.");
    }

    private long Footprint() => new FileInfo(path).Length + Size(path + "-wal") + Size(path + "-shm") + Size(path + "-journal");
    private static long Size(string file) => System.IO.File.Exists(file) ? new FileInfo(file).Length : 0;

    private struct Digest
    {
        internal int Count;
        internal ulong Sum, Xor, Sequence;
        internal long First;
        internal void Add(ulong hash)
        {
            Count++;
            Sum += hash;
            Xor ^= hash;
            Sequence = (Sequence ^ hash) * 1099511628211;
        }
    }

    private sealed record Shape(string Name, string Sql, object[] Arguments, int[] Columns, IEnumerable<int> Ids,
        bool Ordered = false, bool PrepareEach = false, bool NativeCount = false);
    internal sealed record QueryCase(string Name, bool NativeCount, Func<Sample> Run);
}
