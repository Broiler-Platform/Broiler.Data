# P0 · Transaction-aware indexed queries

## Root cause and implementation

`Query.Execute` excluded every transactional table from index planning. `TableTransaction.GetRecordIds` therefore built and sorted the visible ID set on each lookup. Candidate reads then deserialized committed rows through the transactional view. SQL already delegated transactional SELECT to this query path.

The planner now accepts indexes that belong to the underlying committed table. The transaction adds the current staged inserts and updates, removes staged deletions, and sorts the surviving IDs in transaction scan order. The query reads the final transaction-visible values and reevaluates the complete predicate. A committed match alone is insufficient because its current staged values may differ. Unsupported predicates and unrecognized transactional views use the scan path.

For transactional conjunctions with indexed equalities, the planner compares committed candidate counts without materializing each ID list. It selects one necessary conjunct, adds staged rows, and reevaluates the conjunction. This avoids reading all rows in a mailbox when the UID index offers a smaller candidate set. Transactional point lookups with no staged rows and at most one candidate reuse the index result directly.

Source paths are [query planning](../src/Broiler.Data.Query/Query.cs), [transaction staging](../src/Broiler.Data.Tables/TableTransaction.cs), [index ownership](../src/Broiler.Data.Indexes/IndexManager.cs), and [equality candidate counts](../src/Broiler.Data.Indexes/SecondaryIndex.cs).

## Correctness and cost

[The regression](../tests/Broiler.Data.Tests/TransactionIndexOverlayTests.cs) compares indexed results and order with index-free execution. It covers duplicate values, indexed value changes, repeated updates, inserts and deletes, cancellation, rollback, conjunctions, disjunction fallback, range and repeated misses, ordering and pagination, and recovery with a lazy index rebuild.

Candidate processing scales with matches from the chosen committed index and current staged inserts and updates. Sorting also scales with this candidate set. Broad ranges, nonselective equalities, and large staged batches can still be expensive. A lazy index can scan committed rows once after opening. The phase preserves the current isolation model and leaves persisted data formats alone.

## Measured results

Release .NET 10 on Windows x64, Ryzen 7 5800X. The matched typed-query fixture uses a journal database, one Integer index, deterministic IDs, one warmup, and seven measured repetitions per cell. Each query validates its result count. Values are median ± median absolute deviation (MAD). Candidate rows are derived from plan selection and the known fixture cardinalities. They exclude BCL index-tree comparisons and count the rows examined in these unlimited probes. The earlier payload study used an ADO.NET path with a different allocation envelope.

| Committed rows | Query | Before → P0 latency (ms) | Before → P0 managed bytes | Before → P0 candidate rows |
| ---: | --- | ---: | ---: | ---: |
| 100 | committed hit | 0.0031 ± 0.0008 → 0.0029 ± 0.0004 | 264 ± 0 → 264 ± 0 | 1 → 1 |
| 100 | committed miss | 0.0012 ± 0.0001 → 0.0012 ± 0.0001 | 80 ± 0 → 80 ± 0 | 0 → 0 |
| 100 | transaction hit | 0.0610 ± 0.0027 → 0.0028 ± 0.0004 | 13,064 ± 0 → 304 ± 0 | 100 → 1 |
| 100 | transaction miss | 0.0614 ± 0.0006 → 0.0015 ± 0.0001 | 13,008 ± 0 → 120 ± 0 | 100 → 0 |
| 100 | staged insert hit | 0.0657 ± 0.0026 → 0.0034 ± 0.0009 | 13,112 ± 0 → 488 ± 0 | 101 → 1 |
| 100 | staged update hit | 0.0861 ± 0.0028 → 0.0034 ± 0.0005 | 13,024 ± 0 → 504 ± 0 | 101 → 2 |
| 100 | staged miss | 0.0669 ± 0.0029 → 0.0029 ± 0.0001 | 12,968 ± 0 → 504 ± 0 | 101 → 2 |
| 1,000 | committed hit | 0.0022 ± 0.0002 → 0.0032 ± 0.0003 | 264 ± 0 → 264 ± 0 | 1 → 1 |
| 1,000 | committed miss | 0.0012 ± 0.0000 → 0.0017 ± 0.0000 | 80 ± 0 → 80 ± 0 | 0 → 0 |
| 1,000 | transaction hit | 0.7023 ± 0.0305 → 0.0036 ± 0.0001 | 126,584 ± 0 → 304 ± 0 | 1,000 → 1 |
| 1,000 | transaction miss | 0.6802 ± 0.0087 → 0.0021 ± 0.0001 | 126,528 ± 0 → 120 ± 0 | 1,000 → 0 |
| 1,000 | staged insert hit | 0.7282 ± 0.0041 → 0.0036 ± 0.0002 | 126,632 ± 0 → 488 ± 0 | 1,001 → 1 |
| 1,000 | staged update hit | 0.7007 ± 0.0080 → 0.0038 ± 0.0001 | 126,544 ± 0 → 504 ± 0 | 1,001 → 2 |
| 1,000 | staged miss | 0.7089 ± 0.0089 → 0.0038 ± 0.0001 | 126,488 ± 0 → 504 ± 0 | 1,001 → 2 |
| 10,000 | committed hit | 0.0024 ± 0.0002 → 0.0029 ± 0.0002 | 264 ± 0 → 264 ± 0 | 1 → 1 |
| 10,000 | committed miss | 0.0013 ± 0.0000 → 0.0016 ± 0.0001 | 80 ± 0 → 80 ± 0 | 0 → 0 |
| 10,000 | transaction hit | 5.4627 ± 0.0523 → 0.0033 ± 0.0001 | 1,242,584 ± 0 → 304 ± 0 | 10,000 → 1 |
| 10,000 | transaction miss | 5.4972 ± 0.0879 → 0.0018 ± 0.0001 | 1,242,528 ± 0 → 120 ± 0 | 10,000 → 0 |
| 10,000 | staged insert hit | 6.0433 ± 0.1511 → 0.0031 ± 0.0001 | 1,242,632 ± 0 → 488 ± 0 | 10,001 → 1 |
| 10,000 | staged update hit | 5.8821 ± 0.2246 → 0.0034 ± 0.0001 | 1,242,544 ± 0 → 504 ± 0 | 10,001 → 2 |
| 10,000 | staged miss | 5.7843 ± 0.0822 → 0.0033 ± 0.0002 | 1,242,488 ± 0 → 504 ± 0 | 10,001 → 2 |
| 100,000 | committed hit | 0.0031 ± 0.0010 → 0.0025 ± 0.0004 | 264 ± 0 → 264 ± 0 | 1 → 1 |
| 100,000 | committed miss | 0.0015 ± 0.0002 → 0.0020 ± 0.0005 | 80 ± 0 → 80 ± 0 | 0 → 0 |
| 100,000 | transaction hit | 38.8213 ± 4.4544 → 0.0044 ± 0.0003 | 12,573,144 ± 0 → 304 ± 0 | 100,000 → 1 |
| 100,000 | transaction miss | 15.9906 ± 2.6260 → 0.0026 ± 0.0005 | 12,573,088 ± 0 → 120 ± 0 | 100,000 → 0 |
| 100,000 | staged insert hit | 16.6289 ± 0.6855 → 0.0045 ± 0.0004 | 12,573,192 ± 0 → 488 ± 0 | 100,001 → 1 |
| 100,000 | staged update hit | 16.6486 ± 0.2210 → 0.0052 ± 0.0011 | 12,573,104 ± 0 → 504 ± 0 | 100,001 → 2 |
| 100,000 | staged miss | 16.3216 ± 0.2385 → 0.0047 ± 0.0005 | 12,573,048 ± 0 → 504 ± 0 | 100,001 → 2 |

The production Broiler.Mail cache probe imports 10,000 deterministic summaries across four folders in 20 batches of 500, using 782,336 logical metadata bytes and zero body bytes. The engine measurement excludes fixture allocation. Three independent processes per build yielded these medians and MADs.

| Metric | Baseline | P0 |
| --- | ---: | ---: |
| Import latency (ms) | 14706.2914 ± 130.7345 | 1977.9352 ± 11.7299 |
| Import managed bytes | 17,981,975,152 ± 44,008 | 261,736,240 ± 74,600 |
| Peak process working set (bytes) | 75,153,408 ± 102,400 | 73,068,544 ± 81,920 |
| Appended journal bytes | 2,672,821 ± 0 | 2,672,821 ± 0 |

Managed allocation fell 98.54%. Appended bytes describe file growth, with no inference about physical writes. The separate bounded 100,000-summary P0 trial passed import and outcome checks in 5.60 s for import, allocated 3,384,315,984 managed bytes, reached a 192,516,096 byte peak working set during import, and appended 98,929,644 journal bytes during import. It used the same batch size, a 90-second deadline, 512 MiB managed heap limit and 192 MiB sampled disk budget. The intermediate overlay-only run hit the bounded time limit on 100,000 rows. The pre-change baseline was measured at 10,000 Mail summaries and at all four typed-query sizes.

Raw observations, exact commands, Git HEADs and checked-out production source digests are retained in the [baseline](benchmark-runs/optimization-baseline/manifest.json), [overlay-only iteration](benchmark-runs/optimization-p0/manifest.json), and [final P0 run](benchmark-runs/optimization-p0-final/manifest.json). Run `eng/run-optimization.py` against Release builds of the Data benchmark and Mail storage probe to generate a fresh output directory. The digests distinguish these working tree revisions because preexisting modifications and this work share the Git HEAD.

## Validation and phase gate

The Release build, 184 Data unit tests (including journal process-termination and corruption cases), 11 Data integration tests, 13 focused Mail cache tests, and the benchmark result checks passed. The Windows x64 NativeAOT build and journal smoke run passed. P0 cleared its gate before P1 changes started. The coexistence of earlier uncommitted changes and read-only Git metadata prevented independent phase commits in this checkout.
