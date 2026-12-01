# Broiler.Data Integration into Broiler.Mail

> [!WARNING]
> **PREVIEW MILESTONE — HAIRS NON-CERTIFIED**  
> Broiler.Data and its integration adapter `BroilerDataMailCache` are experimental preview components. They have not undergone formal Human-Assisted Independent Review & Security (HAIRS) verification. Neither component should be considered production-ready.

---

## 1. Overview & Architectural Principles

The goal of this milestone was to prepare and implement the first functional integration of **Broiler.Data** into **Broiler.Mail**.

Broiler.Mail is an offline-first desktop/mobile mail client that currently uses `Microsoft.Data.Sqlite` for local mail caching. Because Broiler.Mail is not yet in production, no legacy user data migration was required.

### Core Architectural Decisions
1. **Side-by-Side Coexistence:** The existing SQLite backend (`SqliteMailCache`) remains completely intact and active as the default backend (including in `Broiler.Mail.Windows/CompositionRoot.cs` and `MailCacheFactory.DefaultBackend`). `BroilerDataMailCache` was introduced as an experimental, fully managed alternative selected explicitly via `MailCacheFactory` (`MailCacheBackend.BroilerData`) using a separate `.bdb` database file (`mail-cache.bdb`).
2. **Minimal Non-Intrusive Adapter:** Rather than refactoring the entirety of Broiler.Mail, the integration leverages the existing `IMailCache`, `IMailFolderCache`, `IMailReadStateCache`, `IMailStarStateCache`, and `IMailDeleteCache` contracts.
3. **Pure Managed Execution:** `BroilerDataMailCache` consumes Broiler.Data via standard ADO.NET (`BroilerConnection`, `BroilerCommand`, `BroilerDataReader`) provided by `Broiler.Data.AdoNet`, with zero native binaries or external C dependencies.
4. **Asymptotic Simplicity & Local Reasoning:** The adapter (`BroilerDataMailCache.cs`, 558 lines) and selector (`MailCacheFactory.cs`, 71 lines) remain small, self-contained, and well within the 2.6 MB bounded source complexity constraint.

---

## 2. Integration Architecture

```mermaid
flowchart TD
    subgraph Broiler.Mail Application Layer
        Receiver[IMailReceiver] --> IMailCache
        Reader[IMailReadStateWriter] --> IMailReadStateCache
        Deleter[IMailPermanentDeleter] --> IMailDeleteCache
    end

    subgraph Persistence Selection
        Factory["MailCacheFactory (Default: Sqlite)"] --> SqliteMailCache["SqliteMailCache (Default: mail-cache.db)"]
        Factory --> BroilerDataMailCache["BroilerDataMailCache (Experimental PREVIEW: mail-cache.bdb)"]
    end

    subgraph Storage Engine
        SqliteMailCache --> SQLiteCore["Microsoft.Data.Sqlite / e_sqlite3.dll"]
        BroilerDataMailCache --> AdoNet[Broiler.Data.AdoNet]
        AdoNet --> SqlEngine[Broiler.Data.Sql]
        SqlEngine --> QueryEngine[Broiler.Data.Query]
        QueryEngine --> IndexManager[Broiler.Data.Indexes]
        IndexManager --> TableDatabase[Broiler.Data.Tables]
        TableDatabase --> FileStore["Broiler.Data.File (.bdb)"]
    end
```

### Supported Storage Contracts
`BroilerDataMailCache` implements:
- `IMailCache`:
  - `GetLatestMailboxAsync(AccountId, string, CancellationToken)`: Reads current epoch and last receive timestamp.
  - `ReadSummariesAsync(MailboxKey, int, uint?, CancellationToken)`: Reads message headers ordered by UID descending with cursor pagination (`afterUid`).
  - `SaveSummariesAsync(MailboxKey, IReadOnlyList<MailMessageSummary>, DateTimeOffset, CancellationToken)`: Atomically upserts message headers and updates mailbox sync head.
  - `ReadBodyAsync(MailboxKey, uint, CancellationToken)`: Reads complete decoded message body, embedded CID images, and composition references.
  - `SaveBodyAsync(MailboxKey, MailMessageBody, CancellationToken)`: Atomically saves serialized body JSON and updates attachment flags.
- `IMailFolderCache`:
  - `GetCachedMailboxIdsAsync(AccountId, CancellationToken)`: Lists mailboxes with saved sync heads for an account.
- `IMailReadStateCache`:
  - `UpdateReadStateAsync(MailMessageKey, bool, CancellationToken)`: Updates `is_read` flag without modifying sync timestamps.
- `IMailStarStateCache`:
  - `UpdateStarStateAsync(MailMessageKey, bool, CancellationToken)`: Updates `is_starred` flag without modifying sync timestamps.
- `IMailDeleteCache`:
  - `ReconcilePermanentDeleteAsync(MailMessageKey, CancellationToken)`: Atomically deletes message row while preserving folder sync heads.
- `IDisposable`:
  - Closes ADO.NET connection, flushes file buffers, and removes exclusive lock file (`.bdb.lock`).

---

## 3. Database Schema & Secondary Indexes

The schema was designed to leverage Broiler.Data's typed table engine and index manager:

```sql
CREATE TABLE mailbox_heads (
    account TEXT NOT NULL,
    mailbox TEXT NOT NULL,
    epoch INTEGER NOT NULL,
    received TEXT NOT NULL
);
CREATE INDEX idx_mbheads_account ON mailbox_heads (account);

CREATE TABLE messages (
    account TEXT NOT NULL,
    mailbox TEXT NOT NULL,
    epoch INTEGER NOT NULL,
    uid INTEGER NOT NULL,
    sender TEXT NOT NULL,
    subject TEXT NOT NULL,
    received TEXT,
    is_read BOOLEAN NOT NULL,
    is_starred BOOLEAN NOT NULL,
    body BLOB,
    has_attachments BOOLEAN
);
CREATE INDEX idx_msg_mailbox ON messages (mailbox);
CREATE INDEX idx_msg_uid ON messages (uid);
```

### Schema Adaptation Highlights
- **Data Types:** Column types map to `Broiler.Data.Tables.DataType` (`TEXT`, `INTEGER`, `BOOLEAN`, `BLOB`).
- **Index Acceleration:** Queries filtering by `mailbox` or `uid` are accelerated by `idx_msg_mailbox` and `idx_msg_uid`, providing logarithmic point/range lookups.
- **Upsert Handling:** Rather than relying on SQLite-specific `ON CONFLICT(...) DO UPDATE` clauses, `BroilerDataMailCache` performs transactional upserts:
  - For `mailbox_heads`: Deletes existing head and inserts new head in a single transaction.
  - For `messages`: Queries existing row state to preserve existing body/attachment marks, then issues index-accelerated `UPDATE` or `INSERT`.

---

## 4. Automated Test Validation

An automated integration test suite (`BroilerDataMailCacheTests`) was created in `Broiler.Mail.Tests`, validating backend selection, complete mail-cache workflows, and close/reopen persistence across fresh and reopened databases:

| Test Case | Description | Result |
| :--- | :--- | :---: |
| `HeadersAndCompleteDecodedBodySurviveReopen...` | Verifies summaries, plain/HTML text, CID embedded images, composition references, and reopen. | **PASS** |
| `NewEmptyEpochBecomesLatest...` | Verifies epoch isolation and that prior epoch bodies cannot be read under a new epoch. | **PASS** |
| `InvalidBatchAndCancellation...` | Verifies validation rejects cross-account batches and cancellation leaves data untouched. | **PASS** |
| `UpdateReadStateAndStarStatePersist...` | Verifies metadata flag updates (`is_read`, `is_starred`) persist across database reopen. | **PASS** |
| `ReconcilePermanentDeleteRemovesMessage...` | Verifies confirmed message deletion removes row while leaving folder timestamps intact. | **PASS** |
| `QueryMessagesByFolderFiltersCorrectly...` | Verifies folder isolation between INBOX and Sent and mailbox catalog enumeration. | **PASS** |
| `LockFileIsCreatedAndCleanedUpOnDispose` | Verifies `.bdb.lock` is created on open and cleanly removed upon `Dispose()`. | **PASS** |
| `PaginationWithAfterUidAndLimitWorksAsExpected` | Verifies descending keyset cursor pagination (`afterUid`) and `LIMIT`. | **PASS** |
| `MailCacheFactoryDefaultsToSqliteAndAllowsOptInToBroilerData` | Verifies SQLite remains the default (`mail-cache.db`) and Broiler.Data can be selected explicitly (`mail-cache.bdb`). | **PASS** |
| `CompleteMailCacheWorkflowViaFactorySurvivesReopenAndPreservesSeparateFiles` | Verifies full mail-cache lifecycle (init, store headers/body/attachments, flag updates, upsert preserving body, delete, close/reopen) and side-by-side coexistence with SQLite. | **PASS** |

### Build & Regression Verification Results
All builds completed with **0 warnings and 0 errors**:
- `Broiler.Mail.Infrastructure.csproj`
- `Broiler.Mail.Windows.csproj` (confirming `CompositionRoot.cs` default SQLite wiring remains intact)
- `Broiler.Mail.Tests.csproj`

Targeted and expanded test runs (with `--blame-hang-timeout 30s`):
- `Broiler.Mail.Tests` (`SqliteMailCacheTests` baseline): **8/8 PASSED** (476 ms)
- `Broiler.Mail.Tests` (`BroilerDataMailCacheTests`): **10/10 PASSED** (1 s)
- `Broiler.Mail.Tests` (`*CacheTests`: `AttachmentCacheTests`, `BroilerDataMailCacheTests`, `CacheRecoveryTests`, `SqliteMailCacheTests`): **28/28 PASSED** (821 ms)
- `Broiler.Mail.Tests` (`StarCacheMigrationTests` + `ProfileStorage*`): **45/45 PASSED** (4 s)
- `Broiler.Data.slnx` (`Broiler.Data.Tests`): **133/133 PASSED** (2 s)
- `Broiler.Data.slnx` (`Broiler.Data.IntegrationTests`): **11/11 PASSED** (316 ms)
- Total verified non-overlapping test executions: **217 tests passing with 0 failures.**
