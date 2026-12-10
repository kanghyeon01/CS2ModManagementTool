/* Windows side of the platform layer. Everything starts without a console window. */
#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif
#include <windows.h>
#include <shellapi.h>
#include <tlhelp32.h>

#include <stdlib.h>
#include <string.h>
#include <wchar.h>

#include "plat.h"
#include "util.h"

static HANDLE g_mutex;

static wchar_t *W(const char *s) {
    if (!s) return NULL;
    int n = MultiByteToWideChar(CP_UTF8, 0, s, -1, NULL, 0);
    wchar_t *w = (wchar_t *)malloc(sizeof(wchar_t) * (size_t)(n > 0 ? n : 1));
    if (n > 0) MultiByteToWideChar(CP_UTF8, 0, s, -1, w, n);
    else w[0] = 0;
    return w;
}

static char *U(const wchar_t *w) {
    int n = WideCharToMultiByte(CP_UTF8, 0, w, -1, NULL, 0, NULL, NULL);
    char *s = (char *)malloc((size_t)(n > 0 ? n : 1));
    if (n > 0) WideCharToMultiByte(CP_UTF8, 0, w, -1, s, n, NULL, NULL);
    else s[0] = 0;
    return s;
}

/* Command-line quoting as the Microsoft C runtime parses it. */
static void quote_arg(sbuf *sb, const char *a) {
    if (*a && !strpbrk(a, " \t\n\v\"")) {
        sb_append(sb, a);
        return;
    }
    sb_append(sb, "\"");
    for (const char *p = a;; p++) {
        size_t bs = 0;
        while (*p == '\\') { p++; bs++; }
        if (!*p) {
            for (size_t i = 0; i < bs * 2; i++) sb_append(sb, "\\");
            break;
        }
        if (*p == '"') {
            for (size_t i = 0; i < bs * 2 + 1; i++) sb_append(sb, "\\");
            sb_append(sb, "\"");
        } else {
            for (size_t i = 0; i < bs; i++) sb_append(sb, "\\");
            sb_append_n(sb, p, 1);
        }
    }
    sb_append(sb, "\"");
}

static wchar_t *command_line(char *const argv[]) {
    sbuf sb;
    sb_init(&sb);
    for (int i = 0; argv[i]; i++) {
        if (i) sb_append(&sb, " ");
        quote_arg(&sb, argv[i]);
    }
    wchar_t *w = W(sb_str(&sb));
    sb_free(&sb);
    return w;
}

static HANDLE open_inheritable(const char *path, int write) {
    SECURITY_ATTRIBUTES sa = {sizeof sa, NULL, TRUE};
    wchar_t *w = W(path ? path : "NUL");
    HANDLE h = CreateFileW(w, write ? GENERIC_WRITE : GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, &sa,
                           write ? CREATE_ALWAYS : OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    free(w);
    return h;
}

int plat_run(char *const argv[], const char *stdin_data, const char *out_path, int timeout_s, const char *tmp_dir) {
    char in_path[MAX_PATH * 3] = "";
    if (stdin_data) {
        snprintf(in_path, sizeof in_path, "%s\\stdin-%lu-%lu.tmp", tmp_dir ? tmp_dir : ".", (unsigned long)GetCurrentProcessId(),
                 (unsigned long)GetTickCount());
        FILE *f = plat_fopen(in_path, "wb");
        if (!f) return -1;
        fwrite(stdin_data, 1, strlen(stdin_data), f);
        fclose(f);
    }
    HANDLE hin = open_inheritable(stdin_data ? in_path : NULL, 0);
    HANDLE hout = open_inheritable(out_path, 1);
    STARTUPINFOW si;
    PROCESS_INFORMATION pi;
    memset(&si, 0, sizeof si);
    memset(&pi, 0, sizeof pi);
    si.cb = sizeof si;
    si.dwFlags = STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW;
    si.wShowWindow = SW_HIDE;
    si.hStdInput = hin;
    si.hStdOutput = hout;
    si.hStdError = hout;
    wchar_t *cmd = command_line(argv);
    HANDLE job = CreateJobObjectW(NULL, NULL);
    BOOL ok = CreateProcessW(NULL, cmd, NULL, NULL, TRUE, CREATE_NO_WINDOW | CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT, NULL, NULL, &si, &pi);
    free(cmd);
    CloseHandle(hin);
    CloseHandle(hout);
    int rc = -1;
    if (ok) {
        if (job) AssignProcessToJobObject(job, pi.hProcess);
        ResumeThread(pi.hThread);
        DWORD w = WaitForSingleObject(pi.hProcess, timeout_s > 0 ? (DWORD)timeout_s * 1000u : INFINITE);
        if (w == WAIT_TIMEOUT) {
            if (job) TerminateJobObject(job, 124);
            TerminateProcess(pi.hProcess, 124);
            WaitForSingleObject(pi.hProcess, 10000);
            rc = 124;
        } else {
            DWORD code = 1;
            GetExitCodeProcess(pi.hProcess, &code);
            rc = (int)code;
        }
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
    } else if (GetLastError() == ERROR_FILE_NOT_FOUND || GetLastError() == ERROR_PATH_NOT_FOUND) {
        rc = 127;
    }
    if (job) CloseHandle(job);
    if (in_path[0]) plat_remove(in_path);
    return rc;
}

int plat_spawn_detached(char *const argv[]) {
    STARTUPINFOW si;
    PROCESS_INFORMATION pi;
    memset(&si, 0, sizeof si);
    si.cb = sizeof si;
    wchar_t *cmd = command_line(argv);
    BOOL ok = CreateProcessW(NULL, cmd, NULL, NULL, FALSE, CREATE_NO_WINDOW | DETACHED_PROCESS | CREATE_BREAKAWAY_FROM_JOB, NULL, NULL, &si, &pi);
    if (!ok) ok = CreateProcessW(NULL, cmd, NULL, NULL, FALSE, CREATE_NO_WINDOW | DETACHED_PROCESS, NULL, NULL, &si, &pi);
    free(cmd);
    if (!ok) return -1;
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return 0;
}

void plat_sleep(double s) {
    if (s > 0) Sleep((DWORD)(s * 1000));
}

double plat_now(void) {
    FILETIME ft;
    GetSystemTimeAsFileTime(&ft);
    ULARGE_INTEGER u;
    u.LowPart = ft.dwLowDateTime;
    u.HighPart = ft.dwHighDateTime;
    return (double)(u.QuadPart - 116444736000000000ULL) / 1e7;
}

double plat_boot_time(void) { return plat_now() - (double)GetTickCount64() / 1000.0; }

double plat_idle_seconds(void) {
    LASTINPUTINFO li;
    li.cbSize = sizeof li;
    if (!GetLastInputInfo(&li)) return 0;
    return (double)(DWORD)(GetTickCount() - li.dwTime) / 1000.0;
}

int plat_process_running(const char *image) {
    wchar_t *w = W(image);
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    int found = 0;
    if (snap != INVALID_HANDLE_VALUE) {
        PROCESSENTRY32W pe;
        pe.dwSize = sizeof pe;
        for (BOOL ok = Process32FirstW(snap, &pe); ok && !found; ok = Process32NextW(snap, &pe))
            if (_wcsicmp(pe.szExeFile, w) == 0) found = 1;
        CloseHandle(snap);
    }
    free(w);
    return found;
}

FILE *plat_fopen(const char *path, const char *mode) {
    wchar_t *wp = W(path), *wm = W(mode);
    FILE *f = _wfopen(wp, wm);
    free(wp);
    free(wm);
    return f;
}

int plat_exists(const char *path) {
    wchar_t *w = W(path);
    DWORD a = GetFileAttributesW(w);
    free(w);
    return a != INVALID_FILE_ATTRIBUTES;
}

int plat_is_dir(const char *path) {
    wchar_t *w = W(path);
    DWORD a = GetFileAttributesW(w);
    free(w);
    return a != INVALID_FILE_ATTRIBUTES && (a & FILE_ATTRIBUTE_DIRECTORY);
}

int plat_mkdirs(const char *path) {
    char buf[4096];
    snprintf(buf, sizeof buf, "%s", path);
    for (char *p = buf; *p; p++)
        if (*p == '/') *p = '\\';
    for (char *p = buf + 3; *p; p++) {
        if (*p == '\\') {
            *p = '\0';
            wchar_t *w = W(buf);
            CreateDirectoryW(w, NULL);
            free(w);
            *p = '\\';
        }
    }
    wchar_t *w = W(buf);
    BOOL ok = CreateDirectoryW(w, NULL) || GetLastError() == ERROR_ALREADY_EXISTS;
    free(w);
    return ok ? 0 : -1;
}

int plat_remove(const char *path) {
    wchar_t *w = W(path);
    BOOL ok = DeleteFileW(w);
    free(w);
    return ok ? 0 : -1;
}

int plat_rename(const char *from, const char *to) {
    wchar_t *a = W(from), *b = W(to);
    BOOL ok = MoveFileExW(a, b, MOVEFILE_REPLACE_EXISTING | MOVEFILE_COPY_ALLOWED);
    free(a);
    free(b);
    return ok ? 0 : -1;
}

int plat_rmtree(const char *path) {
    if (!plat_exists(path)) return 0;
    char *sys = plat_getenv("SystemRoot");
    char cmd[MAX_PATH * 3];
    snprintf(cmd, sizeof cmd, "%s\\System32\\cmd.exe", sys ? sys : "C:\\Windows");
    free(sys);
    char *argv[] = {cmd, "/d", "/c", "rmdir", "/s", "/q", (char *)path, NULL};
    return plat_run(argv, NULL, NULL, 300, NULL);
}

char *plat_getenv(const char *name) {
    wchar_t *w = W(name);
    wchar_t buf[32768];
    DWORD n = GetEnvironmentVariableW(w, buf, 32768);
    free(w);
    return n > 0 && n < 32768 ? U(buf) : NULL;
}

void plat_setenv(const char *name, const char *value) {
    wchar_t *a = W(name), *b = W(value);
    SetEnvironmentVariableW(a, b);
    free(a);
    free(b);
}

char *plat_self_path(void) {
    wchar_t buf[32768];
    DWORD n = GetModuleFileNameW(NULL, buf, 32768);
    if (n == 0 || n >= 32768) return U(L"cs2mmt-agent.exe");
    return U(buf);
}

char *plat_abspath(const char *path) {
    wchar_t *w = W(path);
    wchar_t buf[32768];
    DWORD n = GetFullPathNameW(w, 32768, buf, NULL);
    free(w);
    if (n == 0 || n >= 32768) {
        size_t l = strlen(path) + 1;
        char *o = (char *)malloc(l);
        memcpy(o, path, l);
        return o;
    }
    return U(buf);
}

int plat_single_instance(const char *lock_path) {
    (void)lock_path;
    g_mutex = CreateMutexW(NULL, TRUE, L"Local\\cs2mmt-agent");
    if (g_mutex && GetLastError() == ERROR_ALREADY_EXISTS) {
        CloseHandle(g_mutex);
        g_mutex = NULL;
        return -1;
    }
    return 0;
}

void plat_release_instance(void) {
    if (g_mutex) {
        ReleaseMutex(g_mutex);
        CloseHandle(g_mutex);
    }
    g_mutex = NULL;
}

void plat_get_args(int *argc, char ***argv) {
    int n = 0;
    wchar_t **wa = CommandLineToArgvW(GetCommandLineW(), &n);
    if (!wa) return;
    char **out = (char **)calloc((size_t)n + 1, sizeof(char *));
    for (int i = 0; i < n; i++) out[i] = U(wa[i]);
    LocalFree(wa);
    *argc = n;
    *argv = out;
}
#endif
