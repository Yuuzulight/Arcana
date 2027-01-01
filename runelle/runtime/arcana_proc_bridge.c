#if defined(_WIN32)
#ifndef _CRT_SECURE_NO_WARNINGS
#define _CRT_SECURE_NO_WARNINGS
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <shellapi.h>
#include <direct.h>
#include <io.h>
#include <limits.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#if defined(_MSC_VER)
#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "shell32.lib")
#endif
#else
#if defined(__APPLE__)
#define _DARWIN_C_SOURCE
#include <mach-o/dyld.h>
#else
#define _POSIX_C_SOURCE 200809L
#endif
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <poll.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/resource.h>
#include <sys/stat.h>
#include <sys/types.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>
#if defined(__linux__)
#include <sys/prctl.h>
#endif
#endif

/* ============================================================================
 * Arcana Portable C11 Process & OS Host Bridge for Runelle 1.1.0
 *
 * Interoperates strictly via the public Runelle Stage-4 managed-heap ABI:
 *   r4_alloc, r4_realloc, r4_free, r4_len, r4_get8, r4_set8.
 *
 * Supports Linux x64/ARM64, macOS ARM64/x64, and Windows x64 MSVC (/std:c11).
 * Every exported arc_* symbol uses <= 8 int32_t parameters and returns int32_t.
 * ============================================================================
 */

extern int32_t r4_alloc(int32_t bytes);
extern int32_t r4_realloc(int32_t h, int32_t new_bytes);
extern int32_t r4_free(int32_t h);
extern int32_t r4_len(int32_t h);
extern int32_t r4_get8(int32_t h, int32_t idx);
extern int32_t r4_set8(int32_t h, int32_t idx, int32_t v);

enum {
    ARC_MAX_PROCS = 256,
    ARC_STDERR_CAP = 4096
};

static volatile sig_atomic_t g_arc_shutdown = 0;

/* --- Managed Handle Helpers --- */

static char *arc_dup_cstr(int32_t h, size_t *out_len) {
    if (h <= 0) return NULL;
    int32_t n = r4_len(h);
    if (n < 0) return NULL;
    size_t un = (size_t)n;
    char *buf = (char *)malloc(un + 1U);
    if (!buf) return NULL;
    for (size_t i = 0; i < un; i++) {
        uint8_t b = (uint8_t)(r4_get8(h, (int32_t)i) & 0xFF);
        if (b == 0) {
            free(buf);
            return NULL;
        }
        buf[i] = (char)b;
    }
    buf[un] = '\0';
    if (out_len) *out_len = un;
    return buf;
}

static uint8_t *arc_dup_bytes(int32_t h, size_t *out_len) {
    if (h <= 0) {
        if (out_len) *out_len = 0;
        return NULL;
    }
    int32_t n = r4_len(h);
    if (n <= 0) {
        if (out_len) *out_len = 0;
        return NULL;
    }
    size_t un = (size_t)n;
    uint8_t *buf = (uint8_t *)malloc(un);
    if (!buf) return NULL;
    for (size_t i = 0; i < un; i++) {
        buf[i] = (uint8_t)(r4_get8(h, (int32_t)i) & 0xFF);
    }
    if (out_len) *out_len = un;
    return buf;
}

static int32_t arc_make_handle(const uint8_t *data, size_t len) {
    if (len > (size_t)INT32_MAX) return -1;
    int32_t h = r4_alloc((int32_t)len);
    for (size_t i = 0; i < len; i++) {
        (void)r4_set8(h, (int32_t)i, (int32_t)data[i]);
    }
    return h;
}

static int32_t arc_make_cstr_handle(const char *s) {
    if (!s) return -1;
    return arc_make_handle((const uint8_t *)s, strlen(s));
}

typedef struct {
    char **items;
    size_t count;
    size_t cap;
} ArcStrList;

static void arc_strlist_free(ArcStrList *list) {
    if (!list) return;
    for (size_t i = 0; i < list->count; i++) {
        free(list->items[i]);
    }
    free(list->items);
    list->items = NULL;
    list->count = 0;
    list->cap = 0;
}

static int arc_strlist_push(ArcStrList *list, const char *s, size_t len) {
    if (list->count + 1U > list->cap) {
        size_t ncap = list->cap ? list->cap * 2U : 16U;
        char **ni = (char **)realloc(list->items, ncap * sizeof(char *));
        if (!ni) return -1;
        list->items = ni;
        list->cap = ncap;
    }
    char *copy = (char *)malloc(len + 1U);
    if (!copy) return -1;
    if (len > 0) memcpy(copy, s, len);
    copy[len] = '\0';
    list->items[list->count++] = copy;
    return 0;
}

static int arc_parse_nul_list(int32_t h, ArcStrList *out) {
    out->items = NULL;
    out->count = 0;
    out->cap = 0;
    if (h <= 0) return 0;
    int32_t n = r4_len(h);
    if (n <= 0) return 0;
    size_t un = (size_t)n;
    uint8_t *raw = (uint8_t *)malloc(un);
    if (!raw) return -1;
    for (size_t i = 0; i < un; i++) {
        raw[i] = (uint8_t)(r4_get8(h, (int32_t)i) & 0xFF);
    }
    size_t start = 0;
    while (start < un) {
        size_t end = start;
        while (end < un && raw[end] != 0) end++;
        if (arc_strlist_push(out, (const char *)(raw + start), end - start) != 0) {
            free(raw);
            arc_strlist_free(out);
            return -1;
        }
        start = end + 1U;
    }
    free(raw);
    return 0;
}

typedef struct {
    int used;
    int running;
    int exit_code;
    int32_t os_pid;
    uint8_t stderr_buf[ARC_STDERR_CAP];
    size_t stderr_len;
#if defined(_WIN32)
    HANDLE h_proc;
    HANDLE h_job;
    HANDLE h_in_w;
    HANDLE h_out_r;
    HANDLE h_err_r;
#else
    pid_t pid;
    int fd_in_w;
    int fd_out_r;
    int fd_err_r;
    int reaped;
#endif
} ArcProcSlot;

static ArcProcSlot g_procs[ARC_MAX_PROCS];

static void arc_append_stderr(ArcProcSlot *slot, const uint8_t *data, size_t n) {
    if (!slot || n == 0) return;
    if (n >= ARC_STDERR_CAP) {
        memcpy(slot->stderr_buf, data + (n - ARC_STDERR_CAP), ARC_STDERR_CAP);
        slot->stderr_len = ARC_STDERR_CAP;
        return;
    }
    if (slot->stderr_len + n > ARC_STDERR_CAP) {
        size_t drop = (slot->stderr_len + n) - ARC_STDERR_CAP;
        size_t keep = slot->stderr_len - drop;
        memmove(slot->stderr_buf, slot->stderr_buf + drop, keep);
        slot->stderr_len = keep;
    }
    memcpy(slot->stderr_buf + slot->stderr_len, data, n);
    slot->stderr_len += n;
}

static ArcProcSlot *arc_slot(int32_t h) {
    if (h < 1 || h > ARC_MAX_PROCS) return NULL;
    ArcProcSlot *slot = &g_procs[h - 1];
    if (!slot->used) return NULL;
    return slot;
}

static int32_t arc_alloc_slot(void) {
    for (int i = 0; i < ARC_MAX_PROCS; i++) {
        if (!g_procs[i].used) {
            memset(&g_procs[i], 0, sizeof(ArcProcSlot));
            g_procs[i].used = 1;
            g_procs[i].exit_code = -1;
#if !defined(_WIN32)
            g_procs[i].fd_in_w = -1;
            g_procs[i].fd_out_r = -1;
            g_procs[i].fd_err_r = -1;
#endif
            return (int32_t)(i + 1);
        }
    }
    return -1;
}

/* ============================================================================
 * Signals & Parent PID
 * ============================================================================
 */

#if defined(_WIN32)

static BOOL WINAPI arc_console_ctrl_handler(DWORD ctrl_type) {
    if (ctrl_type == CTRL_C_EVENT || ctrl_type == CTRL_BREAK_EVENT || ctrl_type == CTRL_CLOSE_EVENT || ctrl_type == CTRL_SHUTDOWN_EVENT) {
        g_arc_shutdown = 1;
        return TRUE;
    }
    return FALSE;
}

int32_t arc_sig_init(void) {
    (void)SetConsoleCtrlHandler(arc_console_ctrl_handler, TRUE);
    return 0;
}

int32_t arc_sig_triggered(void) {
    return g_arc_shutdown ? 1 : 0;
}

int32_t arc_pid_alive(int32_t pid) {
    if (pid <= 0) return 0;
    HANDLE h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, (DWORD)pid);
    if (!h) return 0;
    DWORD code = 0;
    BOOL ok = GetExitCodeProcess(h, &code);
    CloseHandle(h);
    return (ok && code == STILL_ACTIVE) ? 1 : 0;
}

/* ============================================================================
 * Windows Process Spawning & Supervision (Job Object KILL_ON_JOB_CLOSE)
 * ============================================================================
 */

static void arc_win_sleep_ms(int32_t ms) {
    if (ms > 0) Sleep((DWORD)ms);
}

static int arc_win_append_quoted_arg(char **buf, size_t *len, size_t *cap, const char *arg) {
    size_t alen = strlen(arg);
    int need_quote = (alen == 0);
    for (size_t i = 0; i < alen; i++) {
        if (arg[i] == ' ' || arg[i] == '\t' || arg[i] == '"') {
            need_quote = 1;
            break;
        }
    }
    size_t extra = alen * 2U + 4U;
    if (*len + extra > *cap) {
        size_t ncap = (*cap ? *cap : 256U);
        while (ncap < *len + extra) ncap *= 2U;
        char *nb = (char *)realloc(*buf, ncap);
        if (!nb) return -1;
        *buf = nb;
        *cap = ncap;
    }
    if (*len > 0) (*buf)[(*len)++] = ' ';
    if (!need_quote) {
        memcpy(*buf + *len, arg, alen);
        *len += alen;
    } else {
        (*buf)[(*len)++] = '"';
        size_t bs = 0;
        for (size_t i = 0; i < alen; i++) {
            if (arg[i] == '\\') {
                bs++;
            } else if (arg[i] == '"') {
                for (size_t k = 0; k < bs * 2U + 1U; k++) (*buf)[(*len)++] = '\\';
                (*buf)[(*len)++] = '"';
                bs = 0;
            } else {
                for (size_t k = 0; k < bs; k++) (*buf)[(*len)++] = '\\';
                bs = 0;
                (*buf)[(*len)++] = arg[i];
            }
        }
        for (size_t k = 0; k < bs * 2U; k++) (*buf)[(*len)++] = '\\';
        (*buf)[(*len)++] = '"';
    }
    (*buf)[*len] = '\0';
    return 0;
}

static char *arc_win_build_env_block(const ArcStrList *overrides) {
    LPCH base = GetEnvironmentStringsA();
    if (!base) return NULL;
    ArcStrList merged = {0};
    const char *p = base;
    while (*p) {
        size_t elen = strlen(p);
        const char *eq = strchr(p, '=');
        int overridden = 0;
        if (eq && eq > p) {
            size_t klen = (size_t)(eq - p);
            for (size_t i = 0; i < overrides->count; i++) {
                const char *ov = overrides->items[i];
                const char *oeq = strchr(ov, '=');
                if (oeq && (size_t)(oeq - ov) == klen && _strnicmp(p, ov, klen) == 0) {
                    overridden = 1;
                    break;
                }
            }
        }
        if (!overridden) (void)arc_strlist_push(&merged, p, elen);
        p += elen + 1U;
    }
    FreeEnvironmentStringsA(base);
    for (size_t i = 0; i < overrides->count; i++) {
        (void)arc_strlist_push(&merged, overrides->items[i], strlen(overrides->items[i]));
    }
    size_t total = 1U;
    for (size_t i = 0; i < merged.count; i++) total += strlen(merged.items[i]) + 1U;
    char *block = (char *)malloc(total + 1U);
    if (!block) {
        arc_strlist_free(&merged);
        return NULL;
    }
    size_t pos = 0;
    for (size_t i = 0; i < merged.count; i++) {
        size_t elen = strlen(merged.items[i]);
        memcpy(block + pos, merged.items[i], elen);
        pos += elen;
        block[pos++] = '\0';
    }
    block[pos++] = '\0';
    arc_strlist_free(&merged);
    return block;
}

static void arc_win_drain_stderr(ArcProcSlot *slot) {
    if (!slot || !slot->h_err_r) return;
    DWORD avail = 0;
    while (PeekNamedPipe(slot->h_err_r, NULL, 0, NULL, &avail, NULL) && avail > 0) {
        uint8_t tmp[1024];
        DWORD to_read = avail > sizeof(tmp) ? (DWORD)sizeof(tmp) : avail;
        DWORD got = 0;
        if (!ReadFile(slot->h_err_r, tmp, to_read, &got, NULL) || got == 0) break;
        arc_append_stderr(slot, tmp, (size_t)got);
        avail = 0;
    }
}

static void arc_win_reap(ArcProcSlot *slot) {
    if (!slot || !slot->h_proc || !slot->running) return;
    DWORD wait_res = WaitForSingleObject(slot->h_proc, 0);
    if (wait_res == WAIT_OBJECT_0) {
        DWORD code = 0;
        if (GetExitCodeProcess(slot->h_proc, &code)) slot->exit_code = (int)code;
        slot->running = 0;
    }
}

static void arc_win_close_pipes(ArcProcSlot *slot) {
    if (slot->h_in_w) { CloseHandle(slot->h_in_w); slot->h_in_w = NULL; }
    if (slot->h_out_r) { CloseHandle(slot->h_out_r); slot->h_out_r = NULL; }
    if (slot->h_err_r) { CloseHandle(slot->h_err_r); slot->h_err_r = NULL; }
}

int32_t arc_proc_spawn(int32_t exe_h, int32_t argv_nul_h, int32_t env_add_nul_h) {
    char *exe = arc_dup_cstr(exe_h, NULL);
    if (!exe) return -1;
    ArcStrList args = {0}, envs = {0};
    if (arc_parse_nul_list(argv_nul_h, &args) != 0 || arc_parse_nul_list(env_add_nul_h, &envs) != 0) {
        free(exe);
        arc_strlist_free(&args);
        arc_strlist_free(&envs);
        return -1;
    }
    int32_t id = arc_alloc_slot();
    if (id < 0) {
        free(exe);
        arc_strlist_free(&args);
        arc_strlist_free(&envs);
        return -1;
    }
    ArcProcSlot *slot = &g_procs[id - 1];

    SECURITY_ATTRIBUTES sa;
    memset(&sa, 0, sizeof(sa));
    sa.nLength = sizeof(sa);
    sa.bInheritHandle = TRUE;

    HANDLE in_r = NULL, in_w = NULL, out_r = NULL, out_w = NULL, err_r = NULL, err_w = NULL;
    if (!CreatePipe(&in_r, &in_w, &sa, 0) ||
        !CreatePipe(&out_r, &out_w, &sa, 0) ||
        !CreatePipe(&err_r, &err_w, &sa, 0)) {
        if (in_r) CloseHandle(in_r); if (in_w) CloseHandle(in_w);
        if (out_r) CloseHandle(out_r); if (out_w) CloseHandle(out_w);
        if (err_r) CloseHandle(err_r); if (err_w) CloseHandle(err_w);
        slot->used = 0;
        free(exe); arc_strlist_free(&args); arc_strlist_free(&envs);
        return -1;
    }
    SetHandleInformation(in_w, HANDLE_FLAG_INHERIT, 0);
    SetHandleInformation(out_r, HANDLE_FLAG_INHERIT, 0);
    SetHandleInformation(err_r, HANDLE_FLAG_INHERIT, 0);

    char *cmdline = NULL;
    size_t clen = 0, ccap = 0;
    int ok = (arc_win_append_quoted_arg(&cmdline, &clen, &ccap, exe) == 0);
    for (size_t i = 0; ok && i < args.count; i++) {
        ok = (arc_win_append_quoted_arg(&cmdline, &clen, &ccap, args.items[i]) == 0);
    }
    char *env_block = ok ? arc_win_build_env_block(&envs) : NULL;

    HANDLE job = CreateJobObjectA(NULL, NULL);
    if (job) {
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION jeli;
        memset(&jeli, 0, sizeof(jeli));
        jeli.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, &jeli, (DWORD)sizeof(jeli))) {
            CloseHandle(job);
            job = NULL;
        }
    }

    HANDLE restr_tok = NULL;
    HANDLE cur_tok = NULL;
    if (OpenProcessToken(GetCurrentProcess(),
            TOKEN_DUPLICATE | TOKEN_QUERY | TOKEN_ASSIGN_PRIMARY | TOKEN_ADJUST_DEFAULT,
            &cur_tok)) {
        if (!CreateRestrictedToken(cur_tok, DISABLE_MAX_PRIVILEGE,
                0, NULL, 0, NULL, 0, NULL, &restr_tok)) {
            restr_tok = NULL;
        }
        CloseHandle(cur_tok);
    }

    STARTUPINFOA si;
    PROCESS_INFORMATION pi;
    memset(&si, 0, sizeof(si));
    memset(&pi, 0, sizeof(pi));
    si.cb = (DWORD)sizeof(si);
    si.dwFlags = STARTF_USESTDHANDLES;
    si.hStdInput = in_r;
    si.hStdOutput = out_w;
    si.hStdError = err_w;

    BOOL created = FALSE;
    if (ok && env_block && restr_tok) {
        created = CreateProcessAsUserA(restr_tok, NULL, cmdline, NULL, NULL, TRUE,
            CREATE_NO_WINDOW | CREATE_SUSPENDED, env_block, NULL, &si, &pi);
        if (!created) {
            memset(&si, 0, sizeof(si));
            memset(&pi, 0, sizeof(pi));
            si.cb = (DWORD)sizeof(si);
            si.dwFlags = STARTF_USESTDHANDLES;
            si.hStdInput = in_r;
            si.hStdOutput = out_w;
            si.hStdError = err_w;
        }
    }
    if (!created && ok && env_block) {
        created = CreateProcessA(NULL, cmdline, NULL, NULL, TRUE,
            CREATE_NO_WINDOW | CREATE_SUSPENDED, env_block, NULL, &si, &pi);
    }
    if (restr_tok) CloseHandle(restr_tok);
    CloseHandle(in_r); CloseHandle(out_w); CloseHandle(err_w);
    free(cmdline); free(env_block); free(exe);
    arc_strlist_free(&args); arc_strlist_free(&envs);

    if (!created) {
        CloseHandle(in_w); CloseHandle(out_r); CloseHandle(err_r);
        if (job) CloseHandle(job);
        slot->used = 0;
        return -1;
    }
    if (job && !AssignProcessToJobObject(job, pi.hProcess)) {
        CloseHandle(job);
        job = NULL;
    }
    ResumeThread(pi.hThread);
    CloseHandle(pi.hThread);

    slot->h_proc = pi.hProcess;
    slot->h_job = job;
    slot->h_in_w = in_w;
    slot->h_out_r = out_r;
    slot->h_err_r = err_r;
    slot->os_pid = (int32_t)pi.dwProcessId;
    slot->running = 1;
    return id;
}

int32_t arc_proc_pid(int32_t h) {
    ArcProcSlot *slot = arc_slot(h);
    return slot ? slot->os_pid : -1;
}

int32_t arc_proc_write(int32_t h, int32_t data_h) {
    ArcProcSlot *slot = arc_slot(h);
    if (!slot || !slot->h_in_w) return -1;
    size_t len = 0;
    uint8_t *buf = arc_dup_bytes(data_h, &len);
    if (len == 0) return 0;
    if (!buf) return -1;
    size_t sent = 0;
    while (sent < len) {
        DWORD chunk = (len - sent) > 65536U ? 65536U : (DWORD)(len - sent);
        DWORD written = 0;
        if (!WriteFile(slot->h_in_w, buf + sent, chunk, &written, NULL) || written == 0) {
            free(buf);
            return -1;
        }
        sent += (size_t)written;
    }
    free(buf);
    return (int32_t)sent;
}

int32_t arc_proc_read_nb(int32_t h, int32_t max_bytes) {
    ArcProcSlot *slot = arc_slot(h);
    if (!slot || max_bytes <= 0) return -1;
    arc_win_drain_stderr(slot);
    if (!slot->h_out_r) return -1;
    DWORD avail = 0;
    if (!PeekNamedPipe(slot->h_out_r, NULL, 0, NULL, &avail, NULL)) {
        arc_win_drain_stderr(slot);
        arc_win_reap(slot);
        return -1;
    }
    if (avail == 0) {
        arc_win_reap(slot);
        return 0;
    }
    DWORD to_read = (DWORD)max_bytes;
    if (avail < to_read) to_read = avail;
    uint8_t *tmp = (uint8_t *)malloc((size_t)to_read);
    if (!tmp) return -1;
    DWORD got = 0;
    if (!ReadFile(slot->h_out_r, tmp, to_read, &got, NULL) || got == 0) {
        free(tmp);
        arc_win_drain_stderr(slot);
        arc_win_reap(slot);
        return -1;
    }
    int32_t out_h = arc_make_handle(tmp, (size_t)got);
    free(tmp);
    return out_h;
}

int32_t arc_proc_stderr(int32_t h) {
    ArcProcSlot *slot = arc_slot(h);
    if (!slot) return arc_make_handle(NULL, 0);
    arc_win_drain_stderr(slot);
    return arc_make_handle(slot->stderr_buf, slot->stderr_len);
}

int32_t arc_proc_alive(int32_t h) {
    ArcProcSlot *slot = arc_slot(h);
    if (!slot) return 0;
    arc_win_reap(slot);
    return slot->running ? 1 : 0;
}

int32_t arc_proc_kill(int32_t h) {
    ArcProcSlot *slot = arc_slot(h);
    if (!slot) return 0;
    arc_win_drain_stderr(slot);
    if (slot->h_job) {
        (void)TerminateJobObject(slot->h_job, 1);
    }
    if (slot->h_proc && slot->running) {
        (void)TerminateProcess(slot->h_proc, 1);
        (void)WaitForSingleObject(slot->h_proc, 2000);
        arc_win_reap(slot);
    }
    arc_win_close_pipes(slot);
    return 0;
}

int32_t arc_proc_close(int32_t h, int32_t wait_ms) {
    ArcProcSlot *slot = arc_slot(h);
    if (!slot) return -1;
    if (slot->h_in_w) { CloseHandle(slot->h_in_w); slot->h_in_w = NULL; }
    int elapsed = 0;
    while (slot->running && elapsed < wait_ms) {
        arc_win_drain_stderr(slot);
        arc_win_reap(slot);
        if (!slot->running) break;
        arc_win_sleep_ms(5);
        elapsed += 5;
    }
    if (slot->running) {
        (void)arc_proc_kill(h);
    }
    arc_win_drain_stderr(slot);
    int code = slot->exit_code;
    arc_win_close_pipes(slot);
    if (slot->h_job) { CloseHandle(slot->h_job); slot->h_job = NULL; }
    if (slot->h_proc) { CloseHandle(slot->h_proc); slot->h_proc = NULL; }
    slot->used = 0;
    return (int32_t)code;
}

int32_t arc_realpath(int32_t path_h) {
    char *p = arc_dup_cstr(path_h, NULL);
    if (!p) return -1;
    char out[MAX_PATH * 2];
    char *res = _fullpath(out, p, sizeof(out));
    free(p);
    if (!res) return -1;
    return arc_make_cstr_handle(out);
}

int32_t arc_cwd(void) {
    char out[MAX_PATH * 2];
    if (!_getcwd(out, (int)sizeof(out))) return arc_make_cstr_handle(".");
    return arc_make_cstr_handle(out);
}

int32_t arc_exe_dir(void) {
    char out[MAX_PATH * 2];
    DWORD n = GetModuleFileNameA(NULL, out, (DWORD)sizeof(out) - 1U);
    if (n == 0 || n >= sizeof(out) - 1U) return arc_cwd();
    out[n] = '\0';
    for (int i = (int)n - 1; i >= 0; i--) {
        if (out[i] == '\\' || out[i] == '/') {
            out[i] = '\0';
            break;
        }
    }
    return arc_make_cstr_handle(out);
}

int32_t arc_temp_dir(void) {
    char out[MAX_PATH * 2];
    DWORD n = GetTempPathA((DWORD)sizeof(out) - 1U, out);
    if (n == 0 || n >= sizeof(out) - 1U) return arc_make_cstr_handle("C:\\Windows\\Temp");
    while (n > 3 && (out[n - 1] == '\\' || out[n - 1] == '/')) { out[--n] = '\0'; }
    return arc_make_cstr_handle(out);
}

int32_t arc_mkdir_p(int32_t path_h) {
    char *p = arc_dup_cstr(path_h, NULL);
    if (!p || !p[0]) { free(p); return -1; }
    size_t len = strlen(p);
    for (size_t i = 1; i <= len; i++) {
        if (p[i] == '\\' || p[i] == '/' || p[i] == '\0') {
            if (i == 2 && p[1] == ':') continue;
            char saved = p[i];
            p[i] = '\0';
            if (p[0] != '\0') {
                struct _stat64 st;
                if (_stat64(p, &st) != 0) {
                    if (_mkdir(p) != 0 && errno != EEXIST) {
                        free(p);
                        return -1;
                    }
                }
            }
            p[i] = saved;
        }
    }
    free(p);
    return 0;
}

int32_t arc_open_url(int32_t url_h) {
    char *u = arc_dup_cstr(url_h, NULL);
    if (!u) return -1;
    HINSTANCE r = ShellExecuteA(NULL, "open", u, NULL, NULL, SW_SHOWNORMAL);
    free(u);
    return ((intptr_t)r > 32) ? 0 : -1;
}

#else /* POSIX: Linux / macOS */

static void arc_sig_handler(int signo) {
    (void)signo;
    g_arc_shutdown = 1;
}

int32_t arc_sig_init(void) {
    struct sigaction sa;
    memset(&sa, 0, sizeof(sa));
    sa.sa_handler = arc_sig_handler;
    sigemptyset(&sa.sa_mask);
    sa.sa_flags = 0;
    (void)sigaction(SIGINT, &sa, NULL);
    (void)sigaction(SIGTERM, &sa, NULL);
    (void)signal(SIGPIPE, SIG_IGN);
    return 0;
}

int32_t arc_sig_triggered(void) {
    return g_arc_shutdown ? 1 : 0;
}

int32_t arc_pid_alive(int32_t pid) {
    if (pid <= 0) return 0;
    if (kill((pid_t)pid, 0) == 0) return 1;
    return (errno == EPERM) ? 1 : 0;
}

static void arc_posix_sleep_ms(int32_t ms) {
    if (ms <= 0) return;
    struct timespec ts;
    ts.tv_sec = ms / 1000;
    ts.tv_nsec = (long)(ms % 1000) * 1000000L;
    (void)nanosleep(&ts, NULL);
}

static void arc_set_cloexec(int fd) {
    if (fd < 0) return;
    int fl = fcntl(fd, F_GETFD, 0);
    if (fl >= 0) (void)fcntl(fd, F_SETFD, fl | FD_CLOEXEC);
}

static void arc_set_nonblock(int fd) {
    if (fd < 0) return;
    int fl = fcntl(fd, F_GETFL, 0);
    if (fl >= 0) (void)fcntl(fd, F_SETFL, fl | O_NONBLOCK);
}

static void arc_posix_drain_stderr(ArcProcSlot *slot) {
    if (!slot || slot->fd_err_r < 0) return;
    uint8_t tmp[1024];
    for (int iter = 0; iter < 16; iter++) {
        ssize_t n = read(slot->fd_err_r, tmp, sizeof(tmp));
        if (n > 0) {
            size_t got = (size_t)n;
            if (got > sizeof(tmp)) got = sizeof(tmp);
            arc_append_stderr(slot, tmp, got);
        } else if (n == 0) {
            close(slot->fd_err_r);
            slot->fd_err_r = -1;
            break;
        } else {
            if (errno == EINTR) continue;
            break;
        }
    }
}

static void arc_posix_drain_stdout_discard(ArcProcSlot *slot) {
    if (!slot || slot->fd_out_r < 0) return;
    uint8_t tmp[2048];
    for (int iter = 0; iter < 16; iter++) {
        ssize_t n = read(slot->fd_out_r, tmp, sizeof(tmp));
        if (n == 0) {
            close(slot->fd_out_r);
            slot->fd_out_r = -1;
            break;
        } else if (n < 0) {
            if (errno == EINTR) continue;
            break;
        }
    }
}

static void arc_posix_reap(ArcProcSlot *slot) {
    if (!slot || slot->reaped || slot->pid <= 0) return;
    int st = 0;
    pid_t r = waitpid(slot->pid, &st, WNOHANG);
    if (r == slot->pid) {
        slot->reaped = 1;
        slot->running = 0;
        if (WIFEXITED(st)) slot->exit_code = WEXITSTATUS(st);
        else if (WIFSIGNALED(st)) slot->exit_code = 128 + WTERMSIG(st);
        else slot->exit_code = -1;
    } else if (r < 0 && errno == ECHILD) {
        slot->reaped = 1;
        slot->running = 0;
    }
}

static void arc_posix_close_pipes(ArcProcSlot *slot) {
    if (slot->fd_in_w >= 0) { close(slot->fd_in_w); slot->fd_in_w = -1; }
    if (slot->fd_out_r >= 0) { close(slot->fd_out_r); slot->fd_out_r = -1; }
    if (slot->fd_err_r >= 0) { close(slot->fd_err_r); slot->fd_err_r = -1; }
}

int32_t arc_proc_spawn(int32_t exe_h, int32_t argv_nul_h, int32_t env_add_nul_h) {
    char *exe = arc_dup_cstr(exe_h, NULL);
    if (!exe) return -1;
    ArcStrList args = {0}, envs = {0};
    if (arc_parse_nul_list(argv_nul_h, &args) != 0 || arc_parse_nul_list(env_add_nul_h, &envs) != 0) {
        free(exe);
        arc_strlist_free(&args);
        arc_strlist_free(&envs);
        return -1;
    }
    int32_t id = arc_alloc_slot();
    if (id < 0) {
        free(exe);
        arc_strlist_free(&args);
        arc_strlist_free(&envs);
        return -1;
    }
    ArcProcSlot *slot = &g_procs[id - 1];

    int p_in[2] = {-1, -1}, p_out[2] = {-1, -1}, p_err[2] = {-1, -1};
    if (pipe(p_in) != 0 || pipe(p_out) != 0 || pipe(p_err) != 0) {
        if (p_in[0] >= 0) { close(p_in[0]); close(p_in[1]); }
        if (p_out[0] >= 0) { close(p_out[0]); close(p_out[1]); }
        if (p_err[0] >= 0) { close(p_err[0]); close(p_err[1]); }
        slot->used = 0;
        free(exe); arc_strlist_free(&args); arc_strlist_free(&envs);
        return -1;
    }

    char **argv = (char **)calloc(args.count + 2U, sizeof(char *));
    if (!argv) {
        close(p_in[0]); close(p_in[1]);
        close(p_out[0]); close(p_out[1]);
        close(p_err[0]); close(p_err[1]);
        slot->used = 0;
        free(exe); arc_strlist_free(&args); arc_strlist_free(&envs);
        return -1;
    }
    argv[0] = exe;
    for (size_t i = 0; i < args.count; i++) argv[i + 1U] = args.items[i];
    argv[args.count + 1U] = NULL;

    pid_t parent_pid = getpid();
    pid_t pid = fork();
    if (pid < 0) {
        free(argv);
        close(p_in[0]); close(p_in[1]);
        close(p_out[0]); close(p_out[1]);
        close(p_err[0]); close(p_err[1]);
        slot->used = 0;
        free(exe); arc_strlist_free(&args); arc_strlist_free(&envs);
        return -1;
    }
    if (pid == 0) {
        (void)setsid();
#if defined(__linux__)
        if (prctl(PR_SET_PDEATHSIG, SIGKILL, 0, 0, 0) != 0 || getppid() != parent_pid) {
            _exit(126);
        }
        (void)prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0);
#else
        (void)parent_pid;
#endif
        struct rlimit rl_nofile;
        if (getrlimit(RLIMIT_NOFILE, &rl_nofile) == 0) {
            if (rl_nofile.rlim_cur > 1024U) rl_nofile.rlim_cur = 1024U;
            if (rl_nofile.rlim_max > 1024U) rl_nofile.rlim_max = 1024U;
            (void)setrlimit(RLIMIT_NOFILE, &rl_nofile);
        }
        (void)signal(SIGPIPE, SIG_DFL);
        (void)dup2(p_in[0], STDIN_FILENO);
        (void)dup2(p_out[1], STDOUT_FILENO);
        (void)dup2(p_err[1], STDERR_FILENO);
        if (p_in[0] > 2) close(p_in[0]);
        if (p_in[1] > 2) close(p_in[1]);
        if (p_out[0] > 2) close(p_out[0]);
        if (p_out[1] > 2) close(p_out[1]);
        if (p_err[0] > 2) close(p_err[0]);
        if (p_err[1] > 2) close(p_err[1]);
        for (size_t i = 0; i < envs.count; i++) {
            char *eq = strchr(envs.items[i], '=');
            if (eq && eq > envs.items[i]) {
                *eq = '\0';
                (void)setenv(envs.items[i], eq + 1, 1);
            }
        }
        execvp(exe, argv);
        _exit(127);
    }

    close(p_in[0]);
    close(p_out[1]);
    close(p_err[1]);
    arc_set_cloexec(p_in[1]);
    arc_set_cloexec(p_out[0]);
    arc_set_cloexec(p_err[0]);
    arc_set_nonblock(p_in[1]);
    arc_set_nonblock(p_out[0]);
    arc_set_nonblock(p_err[0]);

    free(argv);
    free(exe);
    arc_strlist_free(&args);
    arc_strlist_free(&envs);

    slot->pid = pid;
    slot->os_pid = (int32_t)pid;
    slot->fd_in_w = p_in[1];
    slot->fd_out_r = p_out[0];
    slot->fd_err_r = p_err[0];
    slot->running = 1;
    slot->reaped = 0;
    return id;
}

int32_t arc_proc_pid(int32_t h) {
    ArcProcSlot *slot = arc_slot(h);
    return slot ? slot->os_pid : -1;
}

int32_t arc_proc_write(int32_t h, int32_t data_h) {
    ArcProcSlot *slot = arc_slot(h);
    if (!slot || slot->fd_in_w < 0) return -1;
    size_t len = 0;
    uint8_t *buf = arc_dup_bytes(data_h, &len);
    if (len == 0) return 0;
    if (!buf) return -1;
    size_t sent = 0;
    while (sent < len) {
        ssize_t n = write(slot->fd_in_w, buf + sent, len - sent);
        if (n > 0) {
            sent += (size_t)n;
        } else if (n < 0 && errno == EINTR) {
            continue;
        } else if (n < 0 && (errno == EAGAIN || errno == EWOULDBLOCK)) {
            struct pollfd pfd;
            pfd.fd = slot->fd_in_w;
            pfd.events = POLLOUT;
            pfd.revents = 0;
            int pr = poll(&pfd, 1, 5000);
            if (pr <= 0) {
                free(buf);
                return -1;
            }
        } else {
            free(buf);
            return -1;
        }
    }
    free(buf);
    return (int32_t)sent;
}

int32_t arc_proc_read_nb(int32_t h, int32_t max_bytes) {
    ArcProcSlot *slot = arc_slot(h);
    if (!slot || max_bytes <= 0) return -1;
    arc_posix_drain_stderr(slot);
    if (slot->fd_out_r < 0) {
        arc_posix_reap(slot);
        return -1;
    }
    uint8_t *tmp = (uint8_t *)malloc((size_t)max_bytes);
    if (!tmp) return -1;
    for (;;) {
        ssize_t n = read(slot->fd_out_r, tmp, (size_t)max_bytes);
        if (n > 0) {
            int32_t out_h = arc_make_handle(tmp, (size_t)n);
            free(tmp);
            return out_h;
        }
        if (n == 0) {
            free(tmp);
            close(slot->fd_out_r);
            slot->fd_out_r = -1;
            arc_posix_drain_stderr(slot);
            arc_posix_reap(slot);
            return -1;
        }
        if (errno == EINTR) continue;
        free(tmp);
        if (errno == EAGAIN || errno == EWOULDBLOCK) {
            arc_posix_reap(slot);
            return 0;
        }
        close(slot->fd_out_r);
        slot->fd_out_r = -1;
        arc_posix_drain_stderr(slot);
        arc_posix_reap(slot);
        return -1;
    }
}

int32_t arc_proc_stderr(int32_t h) {
    ArcProcSlot *slot = arc_slot(h);
    if (!slot) return arc_make_handle(NULL, 0);
    arc_posix_drain_stderr(slot);
    return arc_make_handle(slot->stderr_buf, slot->stderr_len);
}

int32_t arc_proc_alive(int32_t h) {
    ArcProcSlot *slot = arc_slot(h);
    if (!slot) return 0;
    arc_posix_reap(slot);
    return slot->running ? 1 : 0;
}

int32_t arc_proc_kill(int32_t h) {
    ArcProcSlot *slot = arc_slot(h);
    if (!slot) return 0;
    arc_posix_drain_stderr(slot);
    if (slot->pid > 0 && !slot->reaped) {
        (void)kill(-slot->pid, SIGKILL);
        (void)kill(slot->pid, SIGKILL);
        int elapsed = 0;
        while (!slot->reaped && elapsed < 2000) {
            arc_posix_reap(slot);
            if (slot->reaped) break;
            arc_posix_sleep_ms(5);
            elapsed += 5;
        }
    }
    arc_posix_drain_stderr(slot);
    arc_posix_close_pipes(slot);
    return 0;
}

int32_t arc_proc_close(int32_t h, int32_t wait_ms) {
    ArcProcSlot *slot = arc_slot(h);
    if (!slot) return -1;
    if (slot->fd_in_w >= 0) { close(slot->fd_in_w); slot->fd_in_w = -1; }
    int elapsed = 0;
    while (!slot->reaped && elapsed < wait_ms) {
        arc_posix_drain_stdout_discard(slot);
        arc_posix_drain_stderr(slot);
        arc_posix_reap(slot);
        if (slot->reaped) break;
        arc_posix_sleep_ms(5);
        elapsed += 5;
    }
    if (!slot->reaped) {
        (void)arc_proc_kill(h);
    }
    arc_posix_drain_stderr(slot);
    int code = slot->exit_code;
    arc_posix_close_pipes(slot);
    slot->used = 0;
    return (int32_t)code;
}

int32_t arc_realpath(int32_t path_h) {
    char *p = arc_dup_cstr(path_h, NULL);
    if (!p) return -1;
    char *rp = realpath(p, NULL);
    if (rp) {
        int32_t out = arc_make_cstr_handle(rp);
        free(rp);
        free(p);
        return out;
    }
    if (p[0] == '/') {
        int32_t out = arc_make_cstr_handle(p);
        free(p);
        return out;
    }
    char cwd[PATH_MAX];
    if (!getcwd(cwd, sizeof(cwd))) {
        int32_t out = arc_make_cstr_handle(p);
        free(p);
        return out;
    }
    size_t cl = strlen(cwd), pl = strlen(p);
    char *joined = (char *)malloc(cl + 1U + pl + 1U);
    if (!joined) { free(p); return -1; }
    memcpy(joined, cwd, cl);
    joined[cl] = '/';
    memcpy(joined + cl + 1U, p, pl + 1U);
    int32_t out = arc_make_cstr_handle(joined);
    free(joined);
    free(p);
    return out;
}

int32_t arc_cwd(void) {
    char cwd[PATH_MAX];
    if (!getcwd(cwd, sizeof(cwd))) return arc_make_cstr_handle(".");
    return arc_make_cstr_handle(cwd);
}

int32_t arc_exe_dir(void) {
    char buf[PATH_MAX];
#if defined(__APPLE__)
    uint32_t sz = (uint32_t)sizeof(buf);
    if (_NSGetExecutablePath(buf, &sz) != 0) return arc_cwd();
    char *rp = realpath(buf, NULL);
    const char *src = rp ? rp : buf;
    size_t len = strlen(src);
    char *dir = (char *)malloc(len + 1U);
    if (!dir) { free(rp); return arc_cwd(); }
    memcpy(dir, src, len + 1U);
    free(rp);
#else
    ssize_t n = readlink("/proc/self/exe", buf, sizeof(buf) - 1U);
    if (n <= 0) return arc_cwd();
    buf[n] = '\0';
    size_t len = (size_t)n;
    char *dir = (char *)malloc(len + 1U);
    if (!dir) return arc_cwd();
    memcpy(dir, buf, len + 1U);
#endif
    char *slash = strrchr(dir, '/');
    if (slash) {
        if (slash == dir) slash[1] = '\0';
        else *slash = '\0';
    } else {
        free(dir);
        return arc_cwd();
    }
    int32_t out = arc_make_cstr_handle(dir);
    free(dir);
    return out;
}

int32_t arc_temp_dir(void) {
    const char *t = getenv("TMPDIR");
    if (!t || !t[0]) t = "/tmp";
    size_t n = strlen(t);
    while (n > 1U && t[n - 1U] == '/') n--;
    return arc_make_handle((const uint8_t *)t, n);
}

int32_t arc_mkdir_p(int32_t path_h) {
    char *p = arc_dup_cstr(path_h, NULL);
    if (!p || !p[0]) { free(p); return -1; }
    size_t len = strlen(p);
    for (size_t i = 1; i <= len; i++) {
        if (p[i] == '/' || p[i] == '\0') {
            char saved = p[i];
            p[i] = '\0';
            if (p[0] != '\0') {
                struct stat st;
                if (stat(p, &st) != 0) {
#if defined(_WIN32)
                    if (_mkdir(p) != 0 && errno != EEXIST) {
#else
                    if (mkdir(p, 0755) != 0 && errno != EEXIST) {
#endif
                        free(p);
                        return -1;
                    }
#if defined(_WIN32)
                } else if ((st.st_mode & _S_IFMT) != _S_IFDIR) {
#else
                } else if (!S_ISDIR(st.st_mode)) {
#endif
                    free(p);
                    return -1;
                }
            }
            p[i] = saved;
        }
    }
    free(p);
    return 0;
}

int32_t arc_open_url(int32_t url_h) {
    char *u = arc_dup_cstr(url_h, NULL);
    if (!u) return -1;
#if defined(__APPLE__)
    const char *opener = "open";
#else
    const char *opener = "xdg-open";
#endif
    pid_t pid = fork();
    if (pid < 0) { free(u); return -1; }
    if (pid == 0) {
        (void)setsid();
        pid_t grand = fork();
        if (grand == 0) {
            int dn = open("/dev/null", O_RDWR);
            if (dn >= 0) {
                (void)dup2(dn, STDIN_FILENO);
                (void)dup2(dn, STDOUT_FILENO);
                (void)dup2(dn, STDERR_FILENO);
                if (dn > 2) close(dn);
            }
            char *av[3];
            av[0] = (char *)opener;
            av[1] = u;
            av[2] = NULL;
            execvp(opener, av);
            _exit(127);
        }
        _exit(grand < 0 ? 1 : 0);
    }
    int st = 0;
    (void)waitpid(pid, &st, 0);
    free(u);
    return (WIFEXITED(st) && WEXITSTATUS(st) == 0) ? 0 : -1;
}

#endif
