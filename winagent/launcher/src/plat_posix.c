/* POSIX side of the platform layer: only for running the agent's tests on Linux. */
#ifndef _WIN32
#define _POSIX_C_SOURCE 200809L
#ifndef _DEFAULT_SOURCE
#define _DEFAULT_SOURCE
#endif

#include <errno.h>
#include <fcntl.h>
#include <signal.h>
#include <stdlib.h>
#include <string.h>
#include <sys/file.h>
#include <sys/stat.h>
#include <sys/time.h>
#include <sys/types.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

#include "plat.h"

static int g_lock_fd = -1;

static char *xstrdup(const char *s) {
    size_t n = strlen(s);
    char *o = (char *)malloc(n + 1);
    if (o) memcpy(o, s, n + 1);
    return o;
}

int plat_run(char *const argv[], const char *stdin_data, const char *out_path, int timeout_s, const char *tmp_dir) {
    char in_path[4096] = "";
    if (stdin_data) {
        snprintf(in_path, sizeof in_path, "%s/stdin-%d-%ld.tmp", tmp_dir ? tmp_dir : "/tmp", (int)getpid(), (long)random());
        int fd = open(in_path, O_WRONLY | O_CREAT | O_TRUNC, 0600);
        if (fd < 0) return -1;
        size_t len = strlen(stdin_data), off = 0;
        while (off < len) {
            ssize_t w = write(fd, stdin_data + off, len - off);
            if (w <= 0) break;
            off += (size_t)w;
        }
        close(fd);
    }
    pid_t pid = fork();
    if (pid < 0) return -1;
    if (pid == 0) {
        setpgid(0, 0);
        int in = open(stdin_data ? in_path : "/dev/null", O_RDONLY);
        int out = open(out_path ? out_path : "/dev/null", O_WRONLY | O_CREAT | O_TRUNC, 0600);
        if (in >= 0) dup2(in, 0);
        if (out >= 0) { dup2(out, 1); dup2(out, 2); }
        execvp(argv[0], argv);
        _exit(127);
    }
    int status = 0, rc = -1;
    double deadline = timeout_s > 0 ? plat_now() + timeout_s : 0;
    for (;;) {
        pid_t r = waitpid(pid, &status, WNOHANG);
        if (r == pid) {
            rc = WIFEXITED(status) ? WEXITSTATUS(status) : 128 + (WIFSIGNALED(status) ? WTERMSIG(status) : 0);
            break;
        }
        if (r < 0 && errno != EINTR) break;
        if (deadline && plat_now() > deadline) {
            kill(-pid, SIGKILL);
            waitpid(pid, &status, 0);
            rc = 124;
            break;
        }
        plat_sleep(0.05);
    }
    if (in_path[0]) unlink(in_path);
    return rc;
}

int plat_spawn_detached(char *const argv[]) {
    pid_t pid = fork();
    if (pid < 0) return -1;
    if (pid == 0) {
        setsid();
        if (fork() == 0) {
            execvp(argv[0], argv);
        }
        _exit(0);
    }
    waitpid(pid, NULL, 0);
    return 0;
}

void plat_sleep(double s) {
    if (s <= 0) return;
    struct timespec ts;
    ts.tv_sec = (time_t)s;
    ts.tv_nsec = (long)((s - (double)ts.tv_sec) * 1e9);
    while (nanosleep(&ts, &ts) != 0 && errno == EINTR) {}
}

double plat_now(void) {
    struct timeval tv;
    gettimeofday(&tv, NULL);
    return (double)tv.tv_sec + tv.tv_usec / 1e6;
}

double plat_boot_time(void) {
    FILE *f = fopen("/proc/uptime", "r");
    double up = 0;
    if (f) {
        if (fscanf(f, "%lf", &up) != 1) up = 0;
        fclose(f);
    }
    return plat_now() - up;
}

double plat_idle_seconds(void) { return 0; }
int plat_process_running(const char *image) { (void)image; return 0; }

FILE *plat_fopen(const char *path, const char *mode) { return fopen(path, mode); }
int plat_exists(const char *path) { struct stat st; return stat(path, &st) == 0; }
int plat_is_dir(const char *path) { struct stat st; return stat(path, &st) == 0 && S_ISDIR(st.st_mode); }

int plat_mkdirs(const char *path) {
    char buf[4096];
    snprintf(buf, sizeof buf, "%s", path);
    for (char *p = buf + 1; *p; p++) {
        if (*p == '/') {
            *p = '\0';
            mkdir(buf, 0755);
            *p = '/';
        }
    }
    return mkdir(buf, 0755) == 0 || errno == EEXIST ? 0 : -1;
}

int plat_remove(const char *path) { return unlink(path); }
int plat_rename(const char *from, const char *to) { return rename(from, to); }

int plat_rmtree(const char *path) {
    char *argv[] = {"rm", "-rf", (char *)path, NULL};
    return plat_run(argv, NULL, NULL, 300, NULL);
}

char *plat_getenv(const char *name) {
    const char *v = getenv(name);
    return v ? xstrdup(v) : NULL;
}

void plat_setenv(const char *name, const char *value) { setenv(name, value, 1); }

char *plat_self_path(void) {
    char buf[4096];
    ssize_t n = readlink("/proc/self/exe", buf, sizeof buf - 1);
    if (n < 0) return xstrdup("cs2mmt-agent");
    buf[n] = '\0';
    return xstrdup(buf);
}

char *plat_abspath(const char *path) {
    char *r = realpath(path, NULL);
    if (r) return r;
    if (path[0] == '/') return xstrdup(path);
    char cwd[4096];
    if (!getcwd(cwd, sizeof cwd)) return xstrdup(path);
    size_t n = strlen(cwd) + strlen(path) + 2;
    char *o = (char *)malloc(n);
    snprintf(o, n, "%s/%s", cwd, path);
    return o;
}

int plat_single_instance(const char *lock_path) {
    g_lock_fd = open(lock_path, O_RDWR | O_CREAT, 0600);
    if (g_lock_fd < 0) return 0;
    if (flock(g_lock_fd, LOCK_EX | LOCK_NB) != 0) {
        close(g_lock_fd);
        g_lock_fd = -1;
        return -1;
    }
    return 0;
}

void plat_release_instance(void) {
    if (g_lock_fd >= 0) close(g_lock_fd);
    g_lock_fd = -1;
}

void plat_get_args(int *argc, char ***argv) { (void)argc; (void)argv; }
#endif
