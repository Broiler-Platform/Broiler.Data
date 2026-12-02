/*
 * Standalone Native SQLite C API Benchmark
 * Compares directly against Broiler.Data NativeAOT and Microsoft.Data.Sqlite
 * using the exact same e_sqlite3.dll binary, schema, dataset, and durability settings.
 */

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <psapi.h>
#include <stdio.h>
#include <stdlib.h>
#include <stdint.h>
#include <string.h>

/* Minimal official SQLite C API declarations (matching e_sqlite3.dll exports) */
typedef struct sqlite3 sqlite3;
typedef struct sqlite3_stmt sqlite3_stmt;
typedef long long sqlite3_int64;
typedef void (*sqlite3_destructor_type)(void*);

#define SQLITE_OK           0
#define SQLITE_ROW          100
#define SQLITE_DONE         101
#define SQLITE_OPEN_READWRITE 0x00000002
#define SQLITE_OPEN_CREATE    0x00000004
#define SQLITE_STATIC       ((sqlite3_destructor_type)0)
#define SQLITE_TRANSIENT    ((sqlite3_destructor_type)-1)

extern int sqlite3_open_v2(const char *filename, sqlite3 **ppDb, int flags, const char *zVfs);
extern int sqlite3_close_v2(sqlite3 *db);
extern int sqlite3_exec(sqlite3 *db, const char *sql, int (*callback)(void*,int,char**,char**), void *arg, char **errmsg);
extern int sqlite3_prepare_v2(sqlite3 *db, const char *zSql, int nByte, sqlite3_stmt **ppStmt, const char **pzTail);
extern int sqlite3_bind_int(sqlite3_stmt *stmt, int idx, int val);
extern int sqlite3_bind_int64(sqlite3_stmt *stmt, int idx, sqlite3_int64 val);
extern int sqlite3_bind_text(sqlite3_stmt *stmt, int idx, const char *val, int nBytes, sqlite3_destructor_type dtor);
extern int sqlite3_bind_null(sqlite3_stmt *stmt, int idx);
extern int sqlite3_step(sqlite3_stmt *stmt);
extern int sqlite3_reset(sqlite3_stmt *stmt);
extern int sqlite3_clear_bindings(sqlite3_stmt *stmt);
extern int sqlite3_finalize(sqlite3_stmt *stmt);
extern sqlite3_int64 sqlite3_column_int64(sqlite3_stmt *stmt, int iCol);
extern const unsigned char *sqlite3_column_text(sqlite3_stmt *stmt, int iCol);
extern int sqlite3_column_bytes(sqlite3_stmt *stmt, int iCol);
extern const char *sqlite3_errmsg(sqlite3 *db);
extern const char *sqlite3_libversion(void);
extern sqlite3_int64 sqlite3_memory_used(void);
extern sqlite3_int64 sqlite3_memory_highwater(int resetFlag);

#define RECORD_COUNT 1000
#define WARMUP_ITERS 1
#define DEFAULT_ITERS 7

typedef struct {
    double create_ms;
    double insert_ms;
    double point_ms;
    double indexed_ms;
    double update_ms;
    double delete_ms;
    double reopen_ms;
    int64_t file_size_bytes;
    int64_t sqlite_mem_highwater;
    SIZE_T peak_working_set;
} BenchResult;

static LARGE_INTEGER g_freq;

static double now_ms(LARGE_INTEGER start, LARGE_INTEGER end) {
    return (double)(end.QuadPart - start.QuadPart) * 1000.0 / (double)g_freq.QuadPart;
}

static void check_rc(sqlite3 *db, int rc, int expected, const char *ctx) {
    if (rc != expected) {
        fprintf(stderr, "SQLite error in %s: rc=%d (expected %d): %s\n",
                ctx, rc, expected, db ? sqlite3_errmsg(db) : "no db");
        exit(1);
    }
}

static void exec_sql(sqlite3 *db, const char *sql, const char *ctx) {
    char *errmsg = NULL;
    int rc = sqlite3_exec(db, sql, NULL, NULL, &errmsg);
    if (rc != SQLITE_OK) {
        fprintf(stderr, "SQLite exec error in %s: %s\n", ctx, errmsg ? errmsg : sqlite3_errmsg(db));
        exit(1);
    }
}

static int64_t get_file_size(const char *path) {
    WIN32_FILE_ATTRIBUTE_DATA data;
    if (!GetFileAttributesExA(path, GetFileExInfoStandard, &data)) {
        return -1;
    }
    LARGE_INTEGER li;
    li.HighPart = (LONG)data.nFileSizeHigh;
    li.LowPart = data.nFileSizeLow;
    return li.QuadPart;
}

static SIZE_T get_peak_working_set(void) {
    PROCESS_MEMORY_COUNTERS pmc;
    if (GetProcessMemoryInfo(GetCurrentProcess(), &pmc, sizeof(pmc))) {
        return pmc.PeakWorkingSetSize;
    }
    return 0;
}

static int cmp_double(const void *a, const void *b) {
    double da = *(const double *)a;
    double db = *(const double *)b;
    return (da > db) - (da < db);
}

static double median_double(double *vals, int n) {
    qsort(vals, (size_t)n, sizeof(double), cmp_double);
    if (n % 2 == 1) return vals[n / 2];
    return 0.5 * (vals[n / 2 - 1] + vals[n / 2]);
}

static void print_compile_options(sqlite3 *db) {
    sqlite3_stmt *stmt = NULL;
    check_rc(db, sqlite3_prepare_v2(db, "PRAGMA compile_options;", -1, &stmt, NULL), SQLITE_OK, "compile_options");
    printf("SQLite compile_options:\n");
    while (sqlite3_step(stmt) == SQLITE_ROW) {
        const unsigned char *opt = sqlite3_column_text(stmt, 0);
        printf("  - %s\n", opt ? (const char *)opt : "");
    }
    sqlite3_finalize(stmt);
}

/*
 * reuse_prepared == 0 -> Variant A: prepare and finalize statement on EVERY query/mutation
 * reuse_prepared == 1 -> Variant B: prepare once, reuse with reset/clear_bindings/bind
 */
static BenchResult run_iteration(const char *db_path, int reuse_prepared) {
    BenchResult res;
    memset(&res, 0, sizeof(res));

    DeleteFileA(db_path);
    (void)sqlite3_memory_highwater(1); /* reset high-water mark */

    sqlite3 *db = NULL;
    LARGE_INTEGER t0, t1;

    /* 1. Creation (DDL + Indexes, PRAGMA synchronous=FULL, journal_mode=DELETE) */
    QueryPerformanceCounter(&t0);
    check_rc(NULL, sqlite3_open_v2(db_path, &db, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE, NULL), SQLITE_OK, "open");
    exec_sql(db, "PRAGMA synchronous = FULL; PRAGMA journal_mode = DELETE;", "pragmas");
    exec_sql(db,
        "CREATE TABLE Messages ("
        "  Id INTEGER NOT NULL PRIMARY KEY,"
        "  FolderId INTEGER NOT NULL,"
        "  Sender TEXT NOT NULL,"
        "  Subject TEXT NOT NULL,"
        "  Body TEXT,"
        "  IsRead BOOLEAN NOT NULL,"
        "  ReceivedTimestamp INTEGER NOT NULL"
        ");"
        "CREATE INDEX idx_msg_sender ON Messages (Sender);",
        "create_table");
    QueryPerformanceCounter(&t1);
    res.create_ms = now_ms(t0, t1);

    /* 2. Batch Insert (1,000 rows, 1 transaction) */
    const char *sql_insert =
        "INSERT INTO Messages (Id, FolderId, Sender, Subject, Body, IsRead, ReceivedTimestamp) "
        "VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7);";
    char sender_buf[64];
    char subject_buf[128];
    char body_buf[128];

    QueryPerformanceCounter(&t0);
    exec_sql(db, "BEGIN TRANSACTION;", "begin_insert");
    if (reuse_prepared) {
        sqlite3_stmt *stmt = NULL;
        check_rc(db, sqlite3_prepare_v2(db, sql_insert, -1, &stmt, NULL), SQLITE_OK, "prep_insert");
        for (int i = 1; i <= RECORD_COUNT; i++) {
            int slen = snprintf(sender_buf, sizeof(sender_buf), "user%d@example.com", i % 20);
            int sublen = snprintf(subject_buf, sizeof(subject_buf), "Email Subject #%d: Work update and project notes", i);
            check_rc(db, sqlite3_bind_int64(stmt, 1, (sqlite3_int64)i), SQLITE_OK, "bind_id");
            check_rc(db, sqlite3_bind_int64(stmt, 2, (sqlite3_int64)(i % 5 + 1)), SQLITE_OK, "bind_f");
            check_rc(db, sqlite3_bind_text(stmt, 3, sender_buf, slen, SQLITE_STATIC), SQLITE_OK, "bind_s");
            check_rc(db, sqlite3_bind_text(stmt, 4, subject_buf, sublen, SQLITE_STATIC), SQLITE_OK, "bind_sub");
            if (i % 5 == 0) {
                check_rc(db, sqlite3_bind_null(stmt, 5), SQLITE_OK, "bind_b_null");
            } else {
                int blen = snprintf(body_buf, sizeof(body_buf), "Body content for message %d with some details.", i);
                check_rc(db, sqlite3_bind_text(stmt, 5, body_buf, blen, SQLITE_STATIC), SQLITE_OK, "bind_b");
            }
            check_rc(db, sqlite3_bind_int(stmt, 6, (i % 2 == 0) ? 1 : 0), SQLITE_OK, "bind_r");
            check_rc(db, sqlite3_bind_int64(stmt, 7, (sqlite3_int64)(1700000000LL + i)), SQLITE_OK, "bind_ts");
            check_rc(db, sqlite3_step(stmt), SQLITE_DONE, "step_insert");
            check_rc(db, sqlite3_reset(stmt), SQLITE_OK, "reset_insert");
            check_rc(db, sqlite3_clear_bindings(stmt), SQLITE_OK, "clear_insert");
        }
        check_rc(db, sqlite3_finalize(stmt), SQLITE_OK, "fin_insert");
    } else {
        for (int i = 1; i <= RECORD_COUNT; i++) {
            sqlite3_stmt *stmt = NULL;
            check_rc(db, sqlite3_prepare_v2(db, sql_insert, -1, &stmt, NULL), SQLITE_OK, "prep_insert_a");
            int slen = snprintf(sender_buf, sizeof(sender_buf), "user%d@example.com", i % 20);
            int sublen = snprintf(subject_buf, sizeof(subject_buf), "Email Subject #%d: Work update and project notes", i);
            check_rc(db, sqlite3_bind_int64(stmt, 1, (sqlite3_int64)i), SQLITE_OK, "bind_id");
            check_rc(db, sqlite3_bind_int64(stmt, 2, (sqlite3_int64)(i % 5 + 1)), SQLITE_OK, "bind_f");
            check_rc(db, sqlite3_bind_text(stmt, 3, sender_buf, slen, SQLITE_STATIC), SQLITE_OK, "bind_s");
            check_rc(db, sqlite3_bind_text(stmt, 4, subject_buf, sublen, SQLITE_STATIC), SQLITE_OK, "bind_sub");
            if (i % 5 == 0) {
                check_rc(db, sqlite3_bind_null(stmt, 5), SQLITE_OK, "bind_b_null");
            } else {
                int blen = snprintf(body_buf, sizeof(body_buf), "Body content for message %d with some details.", i);
                check_rc(db, sqlite3_bind_text(stmt, 5, body_buf, blen, SQLITE_STATIC), SQLITE_OK, "bind_b");
            }
            check_rc(db, sqlite3_bind_int(stmt, 6, (i % 2 == 0) ? 1 : 0), SQLITE_OK, "bind_r");
            check_rc(db, sqlite3_bind_int64(stmt, 7, (sqlite3_int64)(1700000000LL + i)), SQLITE_OK, "bind_ts");
            check_rc(db, sqlite3_step(stmt), SQLITE_DONE, "step_insert_a");
            check_rc(db, sqlite3_finalize(stmt), SQLITE_OK, "fin_insert_a");
        }
    }
    exec_sql(db, "COMMIT;", "commit_insert");
    QueryPerformanceCounter(&t1);
    res.insert_ms = now_ms(t0, t1);

    /* 3. Point Lookups (1,000 queries) */
    const char *sql_point = "SELECT Subject, Sender FROM Messages WHERE Id = ?1;";
    int64_t total_text_bytes = 0;

    QueryPerformanceCounter(&t0);
    if (reuse_prepared) {
        sqlite3_stmt *stmt = NULL;
        check_rc(db, sqlite3_prepare_v2(db, sql_point, -1, &stmt, NULL), SQLITE_OK, "prep_point");
        for (int i = 1; i <= RECORD_COUNT; i++) {
            check_rc(db, sqlite3_bind_int64(stmt, 1, (sqlite3_int64)i), SQLITE_OK, "bind_point");
            int rc = sqlite3_step(stmt);
            check_rc(db, rc, SQLITE_ROW, "step_point");
            const unsigned char *s0 = sqlite3_column_text(stmt, 0);
            int b0 = sqlite3_column_bytes(stmt, 0);
            const unsigned char *s1 = sqlite3_column_text(stmt, 1);
            int b1 = sqlite3_column_bytes(stmt, 1);
            if (!s0 || !s1) { fprintf(stderr, "Null point result\n"); exit(1); }
            total_text_bytes += b0 + b1;
            check_rc(db, sqlite3_reset(stmt), SQLITE_OK, "reset_point");
            check_rc(db, sqlite3_clear_bindings(stmt), SQLITE_OK, "clear_point");
        }
        check_rc(db, sqlite3_finalize(stmt), SQLITE_OK, "fin_point");
    } else {
        for (int i = 1; i <= RECORD_COUNT; i++) {
            sqlite3_stmt *stmt = NULL;
            check_rc(db, sqlite3_prepare_v2(db, sql_point, -1, &stmt, NULL), SQLITE_OK, "prep_point_a");
            check_rc(db, sqlite3_bind_int64(stmt, 1, (sqlite3_int64)i), SQLITE_OK, "bind_point_a");
            int rc = sqlite3_step(stmt);
            check_rc(db, rc, SQLITE_ROW, "step_point_a");
            const unsigned char *s0 = sqlite3_column_text(stmt, 0);
            int b0 = sqlite3_column_bytes(stmt, 0);
            const unsigned char *s1 = sqlite3_column_text(stmt, 1);
            int b1 = sqlite3_column_bytes(stmt, 1);
            if (!s0 || !s1) { fprintf(stderr, "Null point result\n"); exit(1); }
            total_text_bytes += b0 + b1;
            check_rc(db, sqlite3_finalize(stmt), SQLITE_OK, "fin_point_a");
        }
    }
    QueryPerformanceCounter(&t1);
    res.point_ms = now_ms(t0, t1);
    if (total_text_bytes <= 0) { fprintf(stderr, "Invalid point checksum\n"); exit(1); }

    /* 4. Indexed Lookups (1,000 queries x 50 rows = 50,000 rows) */
    const char *sql_indexed = "SELECT Id, Subject FROM Messages WHERE Sender = ?1;";
    int64_t row_count = 0;
    int64_t id_sum = 0;

    QueryPerformanceCounter(&t0);
    if (reuse_prepared) {
        sqlite3_stmt *stmt = NULL;
        check_rc(db, sqlite3_prepare_v2(db, sql_indexed, -1, &stmt, NULL), SQLITE_OK, "prep_idx");
        for (int i = 1; i <= RECORD_COUNT; i++) {
            int slen = snprintf(sender_buf, sizeof(sender_buf), "user%d@example.com", i % 20);
            check_rc(db, sqlite3_bind_text(stmt, 1, sender_buf, slen, SQLITE_STATIC), SQLITE_OK, "bind_idx");
            int rc;
            while ((rc = sqlite3_step(stmt)) == SQLITE_ROW) {
                id_sum += sqlite3_column_int64(stmt, 0);
                row_count++;
            }
            check_rc(db, rc, SQLITE_DONE, "step_idx_done");
            check_rc(db, sqlite3_reset(stmt), SQLITE_OK, "reset_idx");
            check_rc(db, sqlite3_clear_bindings(stmt), SQLITE_OK, "clear_idx");
        }
        check_rc(db, sqlite3_finalize(stmt), SQLITE_OK, "fin_idx");
    } else {
        for (int i = 1; i <= RECORD_COUNT; i++) {
            sqlite3_stmt *stmt = NULL;
            check_rc(db, sqlite3_prepare_v2(db, sql_indexed, -1, &stmt, NULL), SQLITE_OK, "prep_idx_a");
            int slen = snprintf(sender_buf, sizeof(sender_buf), "user%d@example.com", i % 20);
            check_rc(db, sqlite3_bind_text(stmt, 1, sender_buf, slen, SQLITE_STATIC), SQLITE_OK, "bind_idx_a");
            int rc;
            while ((rc = sqlite3_step(stmt)) == SQLITE_ROW) {
                id_sum += sqlite3_column_int64(stmt, 0);
                row_count++;
            }
            check_rc(db, rc, SQLITE_DONE, "step_idx_done_a");
            check_rc(db, sqlite3_finalize(stmt), SQLITE_OK, "fin_idx_a");
        }
    }
    QueryPerformanceCounter(&t1);
    res.indexed_ms = now_ms(t0, t1);
    if (row_count != RECORD_COUNT * 50 || id_sum != 25025000LL) {
        fprintf(stderr, "Indexed lookup verification failed: count=%lld sum=%lld\n", (long long)row_count, (long long)id_sum);
        exit(1);
    }

    /* 5. Updates (1,000 rows, 1 transaction) */
    const char *sql_update = "UPDATE Messages SET IsRead = ?1 WHERE Id = ?2;";
    QueryPerformanceCounter(&t0);
    exec_sql(db, "BEGIN TRANSACTION;", "begin_update");
    if (reuse_prepared) {
        sqlite3_stmt *stmt = NULL;
        check_rc(db, sqlite3_prepare_v2(db, sql_update, -1, &stmt, NULL), SQLITE_OK, "prep_upd");
        for (int i = 1; i <= RECORD_COUNT; i++) {
            check_rc(db, sqlite3_bind_int(stmt, 1, (i % 2 != 0) ? 1 : 0), SQLITE_OK, "bind_upd_r");
            check_rc(db, sqlite3_bind_int64(stmt, 2, (sqlite3_int64)i), SQLITE_OK, "bind_upd_id");
            check_rc(db, sqlite3_step(stmt), SQLITE_DONE, "step_upd");
            check_rc(db, sqlite3_reset(stmt), SQLITE_OK, "reset_upd");
            check_rc(db, sqlite3_clear_bindings(stmt), SQLITE_OK, "clear_upd");
        }
        check_rc(db, sqlite3_finalize(stmt), SQLITE_OK, "fin_upd");
    } else {
        for (int i = 1; i <= RECORD_COUNT; i++) {
            sqlite3_stmt *stmt = NULL;
            check_rc(db, sqlite3_prepare_v2(db, sql_update, -1, &stmt, NULL), SQLITE_OK, "prep_upd_a");
            check_rc(db, sqlite3_bind_int(stmt, 1, (i % 2 != 0) ? 1 : 0), SQLITE_OK, "bind_upd_r_a");
            check_rc(db, sqlite3_bind_int64(stmt, 2, (sqlite3_int64)i), SQLITE_OK, "bind_upd_id_a");
            check_rc(db, sqlite3_step(stmt), SQLITE_DONE, "step_upd_a");
            check_rc(db, sqlite3_finalize(stmt), SQLITE_OK, "fin_upd_a");
        }
    }
    exec_sql(db, "COMMIT;", "commit_update");
    QueryPerformanceCounter(&t1);
    res.update_ms = now_ms(t0, t1);

    /* 6. Deletes (250 rows, 1 transaction) */
    const char *sql_delete = "DELETE FROM Messages WHERE Id = ?1;";
    QueryPerformanceCounter(&t0);
    exec_sql(db, "BEGIN TRANSACTION;", "begin_delete");
    if (reuse_prepared) {
        sqlite3_stmt *stmt = NULL;
        check_rc(db, sqlite3_prepare_v2(db, sql_delete, -1, &stmt, NULL), SQLITE_OK, "prep_del");
        for (int i = 1; i <= RECORD_COUNT / 4; i++) {
            check_rc(db, sqlite3_bind_int64(stmt, 1, (sqlite3_int64)i), SQLITE_OK, "bind_del");
            check_rc(db, sqlite3_step(stmt), SQLITE_DONE, "step_del");
            check_rc(db, sqlite3_reset(stmt), SQLITE_OK, "reset_del");
            check_rc(db, sqlite3_clear_bindings(stmt), SQLITE_OK, "clear_del");
        }
        check_rc(db, sqlite3_finalize(stmt), SQLITE_OK, "fin_del");
    } else {
        for (int i = 1; i <= RECORD_COUNT / 4; i++) {
            sqlite3_stmt *stmt = NULL;
            check_rc(db, sqlite3_prepare_v2(db, sql_delete, -1, &stmt, NULL), SQLITE_OK, "prep_del_a");
            check_rc(db, sqlite3_bind_int64(stmt, 1, (sqlite3_int64)i), SQLITE_OK, "bind_del_a");
            check_rc(db, sqlite3_step(stmt), SQLITE_DONE, "step_del_a");
            check_rc(db, sqlite3_finalize(stmt), SQLITE_OK, "fin_del_a");
        }
    }
    exec_sql(db, "COMMIT;", "commit_delete");
    QueryPerformanceCounter(&t1);
    res.delete_ms = now_ms(t0, t1);

    check_rc(db, sqlite3_close_v2(db), SQLITE_OK, "close_main");
    db = NULL;

    res.file_size_bytes = get_file_size(db_path);

    /* 7. Reopen & Query (fresh unpooled open from disk + single query + close) */
    const char *sql_reopen = "SELECT Subject FROM Messages WHERE Id = ?1;";
    QueryPerformanceCounter(&t0);
    sqlite3 *db2 = NULL;
    check_rc(NULL, sqlite3_open_v2(db_path, &db2, SQLITE_OPEN_READWRITE, NULL), SQLITE_OK, "reopen");
    sqlite3_stmt *rstmt = NULL;
    check_rc(db2, sqlite3_prepare_v2(db2, sql_reopen, -1, &rstmt, NULL), SQLITE_OK, "prep_reopen");
    check_rc(db2, sqlite3_bind_int64(rstmt, 1, (sqlite3_int64)(RECORD_COUNT / 2)), SQLITE_OK, "bind_reopen");
    check_rc(db2, sqlite3_step(rstmt), SQLITE_ROW, "step_reopen");
    const unsigned char *subj = sqlite3_column_text(rstmt, 0);
    if (!subj || strcmp((const char *)subj, "Email Subject #500: Work update and project notes") != 0) {
        fprintf(stderr, "Reopen verification failed!\n");
        exit(1);
    }
    check_rc(db2, sqlite3_finalize(rstmt), SQLITE_OK, "fin_reopen");
    check_rc(db2, sqlite3_close_v2(db2), SQLITE_OK, "close_reopen");
    QueryPerformanceCounter(&t1);
    res.reopen_ms = now_ms(t0, t1);

    res.sqlite_mem_highwater = sqlite3_memory_highwater(0);
    res.peak_working_set = get_peak_working_set();

    DeleteFileA(db_path);
    return res;
}

static void run_variant(const char *label, const char *temp_dir, int reuse_prepared, int iters) {
    char path[MAX_PATH];
    for (int w = 0; w < WARMUP_ITERS; w++) {
        snprintf(path, sizeof(path), "%s\\native_warm_%d_%d.db", temp_dir, reuse_prepared, w);
        (void)run_iteration(path, reuse_prepared);
    }

    double *c_ms = (double *)malloc(sizeof(double) * (size_t)iters);
    double *i_ms = (double *)malloc(sizeof(double) * (size_t)iters);
    double *p_ms = (double *)malloc(sizeof(double) * (size_t)iters);
    double *x_ms = (double *)malloc(sizeof(double) * (size_t)iters);
    double *u_ms = (double *)malloc(sizeof(double) * (size_t)iters);
    double *d_ms = (double *)malloc(sizeof(double) * (size_t)iters);
    double *r_ms = (double *)malloc(sizeof(double) * (size_t)iters);

    int64_t file_size = 0;
    int64_t max_sqlite_hw = 0;
    SIZE_T max_ws = 0;

    for (int i = 0; i < iters; i++) {
        snprintf(path, sizeof(path), "%s\\native_run_%d_%d.db", temp_dir, reuse_prepared, i);
        BenchResult r = run_iteration(path, reuse_prepared);
        c_ms[i] = r.create_ms;
        i_ms[i] = r.insert_ms;
        p_ms[i] = r.point_ms;
        x_ms[i] = r.indexed_ms;
        u_ms[i] = r.update_ms;
        d_ms[i] = r.delete_ms;
        r_ms[i] = r.reopen_ms;
        file_size = r.file_size_bytes;
        if (r.sqlite_mem_highwater > max_sqlite_hw) max_sqlite_hw = r.sqlite_mem_highwater;
        if (r.peak_working_set > max_ws) max_ws = r.peak_working_set;
        printf("RAW_NATIVE {\"variant\":\"%s\",\"trial\":%d,\"create_ms\":%.6f,\"insert_ms\":%.6f,"
               "\"point_ms\":%.6f,\"indexed_ms\":%.6f,\"update_ms\":%.6f,\"delete_ms\":%.6f,"
               "\"reopen_ms\":%.6f,\"file_bytes\":%lld,\"sqlite_heap\":%lld,\"peak_ws\":%llu}\n",
               reuse_prepared ? "B" : "A", i, r.create_ms, r.insert_ms, r.point_ms, r.indexed_ms,
               r.update_ms, r.delete_ms, r.reopen_ms, (long long)r.file_size_bytes,
               (long long)r.sqlite_mem_highwater, (unsigned long long)r.peak_working_set);
    }

    printf("\n=== Native SQLite C API — %s (median of %d runs) ===\n", label, iters);
    printf("Create (DDL + Index):   %8.3f ms\n", median_double(c_ms, iters));
    printf("Batch Insert (1000):    %8.3f ms\n", median_double(i_ms, iters));
    printf("Point Lookups (1000):   %8.3f ms\n", median_double(p_ms, iters));
    printf("Indexed Lookups (1000): %8.3f ms\n", median_double(x_ms, iters));
    printf("Updates (1000, 1 tx):   %8.3f ms\n", median_double(u_ms, iters));
    printf("Deletes (250, 1 tx):    %8.3f ms\n", median_double(d_ms, iters));
    printf("Reopen & Query:         %8.3f ms\n", median_double(r_ms, iters));
    printf("File Size on Disk:      %lld bytes (%.1f KB)\n", (long long)file_size, (double)file_size / 1024.0);
    printf("SQLite Heap Highwater:  %lld bytes (%.1f KB)\n", (long long)max_sqlite_hw, (double)max_sqlite_hw / 1024.0);
    printf("Peak Working Set:       %llu bytes (%.2f MB)\n", (unsigned long long)max_ws, (double)max_ws / (1024.0 * 1024.0));

    free(c_ms); free(i_ms); free(p_ms); free(x_ms); free(u_ms); free(d_ms); free(r_ms);
}

static void run_read_tx_diagnostic(const char *temp_dir, int iters) {
    char path[MAX_PATH];
    snprintf(path, sizeof(path), "%s\\native_diag_readtx.db", temp_dir);
    DeleteFileA(path);

    sqlite3 *db = NULL;
    check_rc(NULL, sqlite3_open_v2(path, &db, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE, NULL), SQLITE_OK, "diag_open");
    exec_sql(db, "PRAGMA synchronous = FULL; PRAGMA journal_mode = DELETE;", "diag_pragmas");
    exec_sql(db,
        "CREATE TABLE Messages (Id INTEGER NOT NULL PRIMARY KEY, FolderId INTEGER NOT NULL, Sender TEXT NOT NULL, Subject TEXT NOT NULL, Body TEXT, IsRead BOOLEAN NOT NULL, ReceivedTimestamp INTEGER NOT NULL);"
        "CREATE INDEX idx_msg_sender ON Messages (Sender);", "diag_ddl");

    exec_sql(db, "BEGIN TRANSACTION;", "diag_begin_ins");
    sqlite3_stmt *ins = NULL;
    check_rc(db, sqlite3_prepare_v2(db, "INSERT INTO Messages VALUES (?1,?2,?3,?4,?5,?6,?7);", -1, &ins, NULL), SQLITE_OK, "diag_prep_ins");
    char sbuf[64], subbuf[128], bbuf[128];
    for (int i = 1; i <= RECORD_COUNT; i++) {
        int slen = snprintf(sbuf, sizeof(sbuf), "user%d@example.com", i % 20);
        int sublen = snprintf(subbuf, sizeof(subbuf), "Email Subject #%d: Work update and project notes", i);
        sqlite3_bind_int64(ins, 1, i);
        sqlite3_bind_int64(ins, 2, i % 5 + 1);
        sqlite3_bind_text(ins, 3, sbuf, slen, SQLITE_STATIC);
        sqlite3_bind_text(ins, 4, subbuf, sublen, SQLITE_STATIC);
        if (i % 5 == 0) sqlite3_bind_null(ins, 5);
        else { int blen = snprintf(bbuf, sizeof(bbuf), "Body content for message %d with some details.", i); sqlite3_bind_text(ins, 5, bbuf, blen, SQLITE_STATIC); }
        sqlite3_bind_int(ins, 6, (i % 2 == 0) ? 1 : 0);
        sqlite3_bind_int64(ins, 7, 1700000000LL + i);
        check_rc(db, sqlite3_step(ins), SQLITE_DONE, "diag_step_ins");
        sqlite3_reset(ins);
        sqlite3_clear_bindings(ins);
    }
    sqlite3_finalize(ins);
    exec_sql(db, "COMMIT;", "diag_commit_ins");

    double *p_ms = (double *)malloc(sizeof(double) * (size_t)iters);
    double *x_ms = (double *)malloc(sizeof(double) * (size_t)iters);
    sqlite3_stmt *p_stmt = NULL, *x_stmt = NULL;
    check_rc(db, sqlite3_prepare_v2(db, "SELECT Subject, Sender FROM Messages WHERE Id = ?1;", -1, &p_stmt, NULL), SQLITE_OK, "diag_p");
    check_rc(db, sqlite3_prepare_v2(db, "SELECT Id, Subject FROM Messages WHERE Sender = ?1;", -1, &x_stmt, NULL), SQLITE_OK, "diag_x");

    for (int r = -1; r < iters; r++) {
        LARGE_INTEGER t0, t1;
        int64_t tbytes = 0;
        QueryPerformanceCounter(&t0);
        exec_sql(db, "BEGIN;", "diag_r_begin");
        for (int i = 1; i <= RECORD_COUNT; i++) {
            sqlite3_bind_int64(p_stmt, 1, i);
            check_rc(db, sqlite3_step(p_stmt), SQLITE_ROW, "diag_p_step");
            tbytes += sqlite3_column_bytes(p_stmt, 0) + sqlite3_column_bytes(p_stmt, 1);
            sqlite3_reset(p_stmt);
        }
        exec_sql(db, "COMMIT;", "diag_r_end");
        QueryPerformanceCounter(&t1);
        if (r >= 0) p_ms[r] = now_ms(t0, t1);

        int64_t sum = 0;
        QueryPerformanceCounter(&t0);
        exec_sql(db, "BEGIN;", "diag_x_begin");
        for (int i = 1; i <= RECORD_COUNT; i++) {
            int slen = snprintf(sbuf, sizeof(sbuf), "user%d@example.com", i % 20);
            sqlite3_bind_text(x_stmt, 1, sbuf, slen, SQLITE_STATIC);
            while (sqlite3_step(x_stmt) == SQLITE_ROW) sum += sqlite3_column_int64(x_stmt, 0);
            sqlite3_reset(x_stmt);
        }
        exec_sql(db, "COMMIT;", "diag_x_end");
        QueryPerformanceCounter(&t1);
        if (r >= 0) x_ms[r] = now_ms(t0, t1);
        if (tbytes <= 0 || sum != 25025000LL) exit(1);
    }

    printf("\n=== Diagnostic: Native SQLite C API Variant B inside single read tx (eliminates 1,000x LockFileEx) ===\n");
    printf("Point Lookups (1000, 1 read tx):   %8.3f ms\n", median_double(p_ms, iters));
    printf("Indexed Lookups (1000, 1 read tx): %8.3f ms\n", median_double(x_ms, iters));

    sqlite3_finalize(p_stmt);
    sqlite3_finalize(x_stmt);
    sqlite3_close_v2(db);
    DeleteFileA(path);
    free(p_ms); free(x_ms);
}

int main(int argc, char **argv) {
    QueryPerformanceFrequency(&g_freq);

    int iters = DEFAULT_ITERS;
    int print_opts = 0;
    int run_a = 1, run_b = 1, run_diag = 0;

    for (int i = 1; i < argc; i++) {
        if (strcmp(argv[i], "--iterations") == 0 && i + 1 < argc) {
            iters = atoi(argv[++i]);
            if (iters < 1) iters = DEFAULT_ITERS;
        } else if (strcmp(argv[i], "--compile-options") == 0) {
            print_opts = 1;
        } else if (strcmp(argv[i], "--diag-read-tx") == 0) {
            run_diag = 1;
        } else if (strcmp(argv[i], "--variant") == 0 && i + 1 < argc) {
            const char *v = argv[++i];
            if (strcmp(v, "A") == 0 || strcmp(v, "a") == 0) { run_a = 1; run_b = 0; }
            else if (strcmp(v, "B") == 0 || strcmp(v, "b") == 0) { run_a = 0; run_b = 1; }
        }
    }

    printf("============================================================================\n");
    printf("Native SQLite C API Benchmark (e_sqlite3.dll)\n");
    printf("============================================================================\n");
    printf("SQLite Version: %s\n", sqlite3_libversion());
#ifdef _MSC_FULL_VER
    printf("MSVC Compiler: %d\n", _MSC_FULL_VER);
#endif
    printf("Durability: PRAGMA synchronous=FULL, journal_mode=DELETE | Records: %d\n", RECORD_COUNT);

    if (print_opts) {
        sqlite3 *mem = NULL;
        check_rc(NULL, sqlite3_open_v2(":memory:", &mem, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE, NULL), SQLITE_OK, "mem_opts");
        print_compile_options(mem);
        sqlite3_close_v2(mem);
    }

    char temp_base[MAX_PATH];
    GetTempPathA(MAX_PATH, temp_base);
    char temp_dir[MAX_PATH];
    snprintf(temp_dir, sizeof(temp_dir), "%sbroiler_native_sqlite_%lu", temp_base, (unsigned long)GetCurrentProcessId());
    CreateDirectoryA(temp_dir, NULL);

    if (run_a) run_variant("Variant A (Prepare & Finalize Per Query)", temp_dir, 0, iters);
    if (run_b) run_variant("Variant B (Reused Prepared Statements)", temp_dir, 1, iters);
    if (run_diag) run_read_tx_diagnostic(temp_dir, iters);

    RemoveDirectoryA(temp_dir);
    return 0;
}
