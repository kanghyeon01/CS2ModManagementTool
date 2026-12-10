/* cs2mmt-agent: the resident part of the PC agent (Windows GUI program: no window at all).
 *
 *   cs2mmt-agent run --config C:\CS2ModManagementTool\config\agent.toml --mode boot|watch|once [--no-update]
 *
 * boot   after start-up: asks the controllers whether this boot was for a job (Wake-on-LAN);
 *        if so it runs the queued jobs and then shuts down / reboots to Linux / stays on;
 *        otherwise it only watches (watch_after_manual_boot) or exits.
 * watch  takes queued jobs while the PC is idle and the game is not running.
 * once   takes at most one job (tests, manual runs).
 *
 * Each job runs in cs2mmt-worker (C#), started without a window; this program only talks to
 * the controllers (through curl with its options on standard input, so the token never shows in
 * the process list), keeps itself and the worker up to date, and decides what happens after. */
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

#include "json.h"
#include "plat.h"
#include "toml.h"
#include "util.h"

#define VERSION "1.0"

static tconf CFG;
static char *g_config_path; /* absolute */
static char *g_config_dir;
static char *g_workspace, *g_work, *g_tmp, *g_log, *g_token, *g_host;
static char *g_curl;
static char *g_worker_dir; /* where the built worker lives */
static int g_nctl;
static char *g_ctl_id[16], *g_ctl_url[16];

/* ------------------------------------------------------------------ small helpers */
static char *xstrdup(const char *s) {
    size_t n = strlen(s ? s : "");
    char *o = (char *)malloc(n + 1);
    memcpy(o, s ? s : "", n + 1);
    return o;
}

static char *join(const char *a, const char *b) {
    size_t la = strlen(a), n = la + strlen(b) + 2;
    char *o = (char *)malloc(n);
    if (la > 0 && a[la - 1] != '/' && a[la - 1] != '\\') snprintf(o, n, "%s%c%s", a, PATH_SEP, b);
    else snprintf(o, n, "%s%s", a, b);
    return o;
}

static int is_abs(const char *p) {
#ifdef _WIN32
    return (p[0] && p[1] == ':') || p[0] == '\\' || p[0] == '/';
#else
    return p[0] == '/';
#endif
}

/* %VAR% and a leading ~ expanded; relative paths resolved against the config file's folder. */
static char *resolve_path(const char *value) {
    sbuf sb;
    sb_init(&sb);
    const char *s = value;
    if (s[0] == '~' && (s[1] == '/' || s[1] == '\\' || !s[1])) {
        char *home = plat_getenv("USERPROFILE");
        if (!home) home = plat_getenv("HOME");
        sb_append(&sb, home ? home : "");
        free(home);
        s++;
    }
    while (*s) {
        if (*s == '%') {
            const char *e = strchr(s + 1, '%');
            if (e && e > s + 1) {
                char name[256];
                size_t n = (size_t)(e - s - 1) < sizeof name - 1 ? (size_t)(e - s - 1) : sizeof name - 1;
                memcpy(name, s + 1, n);
                name[n] = '\0';
                char *v = plat_getenv(name);
                if (v) {
                    sb_append(&sb, v);
                    free(v);
                    s = e + 1;
                    continue;
                }
            }
        }
        sb_append_n(&sb, s, 1);
        s++;
    }
    char *expanded = sb_take(&sb);
#ifdef _WIN32
    for (char *p = expanded; *p; p++)
        if (*p == '/') *p = '\\';
#endif
    if (is_abs(expanded)) return expanded;
    char *j = join(g_config_dir, expanded);
    free(expanded);
    char *abs = plat_abspath(j);
    free(j);
    return abs;
}

static char *cfg_path(const char *key, const char *def) {
    const char *v = toml_str(&CFG, key, def);
    return v && *v ? resolve_path(v) : NULL;
}

/* ------------------------------------------------------------------ log (work/agent.log) */
static void logf_(const char *level, const char *fmt, ...) __attribute__((format(printf, 2, 3)));
static void logf_(const char *level, const char *fmt, ...) {
    sbuf msg;
    sb_init(&msg);
    va_list ap;
    va_start(ap, fmt);
    char tmp[4096];
    vsnprintf(tmp, sizeof tmp, fmt, ap);
    va_end(ap);
    /* never write the token */
    const char *p = tmp;
    if (g_token && strlen(g_token) >= 6) {
        const char *hit;
        while ((hit = strstr(p, g_token)) != NULL) {
            sb_append_n(&msg, p, (size_t)(hit - p));
            sb_append(&msg, "***");
            p = hit + strlen(g_token);
        }
    }
    sb_append(&msg, p);
    double now = plat_now();
    time_t t = (time_t)now;
    struct tm tmv;
#ifdef _WIN32
    localtime_s(&tmv, &t);
#else
    localtime_r(&t, &tmv);
#endif
    char ts[32];
    strftime(ts, sizeof ts, "%Y-%m-%d %H:%M:%S", &tmv);
    FILE *f = g_log ? plat_fopen(g_log, "ab") : NULL;
    FILE *o = f ? f : stderr;
    fprintf(o, "%s,%03d %s cs2mmt.agent: %s\n", ts, (int)((now - (double)t) * 1000) % 1000, level, sb_str(&msg));
    if (f) fclose(f);
    sb_free(&msg);
}
#define LI(...) logf_("INFO", __VA_ARGS__)
#define LW(...) logf_("WARNING", __VA_ARGS__)
#define LE(...) logf_("ERROR", __VA_ARGS__)

static char *read_all(const char *path, size_t *len) {
    FILE *f = plat_fopen(path, "rb");
    if (!f) return NULL;
    sbuf sb;
    sb_init(&sb);
    char buf[65536];
    size_t n;
    while ((n = fread(buf, 1, sizeof buf, f)) > 0) sb_append_n(&sb, buf, n);
    fclose(f);
    if (len) *len = sb.len;
    return sb_take(&sb);
}

static int write_all(const char *path, const char *data) {
    char *tmp = join(g_tmp, "write.tmp");
    FILE *f = plat_fopen(tmp, "wb");
    if (!f) {
        free(tmp);
        return -1;
    }
    fwrite(data, 1, strlen(data), f);
    fclose(f);
    int rc = plat_rename(tmp, path);
    free(tmp);
    return rc;
}

static char *tail_of(const char *path, size_t max) {
    size_t len = 0;
    char *all = read_all(path, &len);
    if (!all) return xstrdup("");
    if (len > max) {
        char *t = xstrdup(all + len - max);
        free(all);
        return t;
    }
    return all;
}

/* Runs a program, output into a temporary file; returns the exit code and (optionally) the output. */
static int run_out(char *const argv[], const char *stdin_data, int timeout_s, char **out) {
    char name[64];
    static unsigned seq;
    snprintf(name, sizeof name, "out-%u.tmp", ++seq);
    char *path = join(g_tmp, name);
    int rc = plat_run(argv, stdin_data, path, timeout_s, g_tmp);
    if (out) {
        *out = read_all(path, NULL);
        if (!*out) *out = xstrdup("");
    }
    plat_remove(path);
    free(path);
    return rc;
}

/* ------------------------------------------------------------------ controller API via curl */
static void curl_quote(sbuf *sb, const char *s) {
    sb_append(sb, "\"");
    for (; s && *s; s++) {
        if (*s == '"' || *s == '\\') sb_appendf(sb, "\\%c", *s);
        else if (*s == '\n') sb_append(sb, "\\n");
        else if (*s == '\r') sb_append(sb, "\\r");
        else if (*s == '\t') sb_append(sb, "\\t");
        else sb_append_n(sb, s, 1);
    }
    sb_append(sb, "\"");
}

/* Returns the HTTP status (0 on a network error) and the parsed body (may be NULL). */
static int api(int ctl, const char *method, const char *path, const char *body, jnode **out) {
    if (out) *out = NULL;
    sbuf cfg;
    sb_init(&cfg);
    char url[2048];
    const char *base = g_ctl_url[ctl];
    size_t bl = strlen(base);
    while (bl > 0 && base[bl - 1] == '/') bl--;
    snprintf(url, sizeof url, "%.*s%s", (int)bl, base, path);
    sb_append(&cfg, "url = ");
    curl_quote(&cfg, url);
    sb_appendf(&cfg, "\nrequest = \"%s\"\nmax-time = 20\nconnect-timeout = 10\nnoproxy = \"*\"\nsilent\nshow-error\n", method);
    sbuf auth;
    sb_init(&auth);
    sb_appendf(&auth, "Authorization: Bearer %s", g_token);
    sb_append(&cfg, "header = ");
    curl_quote(&cfg, sb_str(&auth));
    sb_free(&auth);
    sb_append(&cfg, "\nheader = \"User-Agent: CS2ModManagementTool-agent/" VERSION "\"\n");
    if (body) {
        sb_append(&cfg, "header = \"Content-Type: application/json\"\ndata-binary = ");
        curl_quote(&cfg, body);
        sb_append(&cfg, "\n");
    }
    sb_append(&cfg, "write-out = \"\\n%{http_code}\"\n");
    char *argv[] = {g_curl, "-K", "-", NULL};
    char *res = NULL;
    int rc = run_out(argv, sb_str(&cfg), 40, &res);
    sb_free(&cfg);
    int status = 0;
    char *nl = strrchr(res, '\n');
    if (rc == 0 && nl) {
        status = atoi(nl + 1);
        *nl = '\0';
        if (out && *res) {
            char err[200];
            *out = json_parse(res, strlen(res), err, sizeof err);
        }
    } else {
        LI("%s %s on %s: curl exit %d %s", method, path, g_ctl_id[ctl], rc, res);
    }
    free(res);
    return status;
}

static int reachable(void) {
    int n = 0;
    for (int i = 0; i < g_nctl; i++)
        if (api(i, "GET", "/api/v1/health", NULL, NULL) == 200) n++;
    return n;
}

static void notify(const char *text, const char *level) {
    sbuf b;
    sb_init(&b);
    sb_append(&b, "{\"text\":");
    sb_json_str(&b, text);
    sb_append(&b, ",\"level\":");
    sb_json_str(&b, level);
    sb_append(&b, "}");
    for (int i = 0; i < g_nctl; i++)
        if (api(i, "POST", "/api/v1/notify", sb_str(&b), NULL) == 200) break;
    sb_free(&b);
}

static void json_write(sbuf *sb, const jnode *n) {
    switch (n->type) {
    case J_NULL: sb_append(sb, "null"); break;
    case J_BOOL: sb_append(sb, n->boolean ? "true" : "false"); break;
    case J_NUM: sb_append(sb, n->str ? n->str : "0"); break;
    case J_STR: sb_json_str(sb, n->str ? n->str : ""); break;
    case J_ARR:
    case J_OBJ:
        sb_append(sb, n->type == J_ARR ? "[" : "{");
        for (const jnode *c = n->child; c; c = c->next) {
            if (c != n->child) sb_append(sb, ",");
            if (n->type == J_OBJ) {
                sb_json_str(sb, c->key ? c->key : "");
                sb_append(sb, ":");
            }
            json_write(sb, c);
        }
        sb_append(sb, n->type == J_ARR ? "]" : "}");
        break;
    }
}

/* "windows" when a controller woke this PC for a job; also returns the job id. */
static int boot_decision(double boot_time, char *job, size_t joblen) {
    char path[128];
    snprintf(path, sizeof path, "/api/v1/boot-decision?boot_time=%lld", (long long)boot_time);
    for (int i = 0; i < g_nctl; i++) {
        jnode *r = NULL;
        int st = api(i, "GET", path, NULL, &r);
        int yes = st == 200 && r && json_text(json_get(r, "action")) && strcmp(json_text(json_get(r, "action")), "windows") == 0;
        if (yes) snprintf(job, joblen, "%s (%s)", json_text(json_get(r, "job_id")) ? json_text(json_get(r, "job_id")) : "?", g_ctl_id[i]);
        json_free(r);
        if (yes) return 1;
    }
    return 0;
}

/* ------------------------------------------------------------------ the worker */
static char **worker_argv(int *n) {
    const tentry *t = toml_find(&CFG, "agent.worker_cmd");
    char **v = (char **)calloc(16, sizeof(char *));
    int k = 0;
    if (t && t->n > 0) {
        for (int i = 0; i < t->n && k < 10; i++) v[k++] = xstrdup(t->items[i]);
    } else {
        char *exe = join(g_worker_dir, "cs2mmt-worker" EXE_SUFFIX);
        v[k++] = exe;
    }
    *n = k;
    return v;
}

static void free_argv(char **v) {
    for (int i = 0; v[i]; i++) free(v[i]);
    free(v);
}

/* Builds the worker from the repository into dest_dir and checks that it loads the config. */
static int build_worker(const char *repo, const char *dest_dir, char **why) {
    char *proj = join(repo, "winagent");
    char *p2 = join(proj, "worker");
    char *csproj = join(p2, "Cs2mmt.Worker.csproj");
    const char *dotnet = toml_str(&CFG, "build.dotnet", "dotnet");
    plat_rmtree(dest_dir);
    char *argv[] = {(char *)dotnet, "build", csproj, "-c", "Release", "-nologo", "-v:minimal", "-o", (char *)dest_dir, NULL};
    char *out = NULL;
    int rc = run_out(argv, NULL, 900, &out);
    free(proj);
    free(p2);
    free(csproj);
    if (rc != 0) {
        size_t l = strlen(out);
        *why = xstrdup(l > 1500 ? out + l - 1500 : out);
        free(out);
        return -1;
    }
    free(out);
    char *exe = join(dest_dir, "cs2mmt-worker" EXE_SUFFIX);
    char *cargv[] = {exe, "check", "--config", g_config_path, NULL};
    rc = run_out(cargv, NULL, 120, &out);
    free(exe);
    if (rc != 0) {
        *why = out;
        return -1;
    }
    free(out);
    return 0;
}

/* Swaps a freshly built worker into place (only when the agent does not use worker_cmd). */
static int install_worker(const char *repo, char **why) {
    char *fresh = xstrdup(g_worker_dir);
    fresh = (char *)realloc(fresh, strlen(fresh) + 8);
    strcat(fresh, ".new");
    char *old = xstrdup(g_worker_dir);
    old = (char *)realloc(old, strlen(old) + 8);
    strcat(old, ".old");
    int rc = build_worker(repo, fresh, why);
    if (rc == 0) {
        plat_rmtree(old);
        if (plat_exists(g_worker_dir) && plat_rename(g_worker_dir, old) != 0) plat_rmtree(g_worker_dir);
        if (plat_rename(fresh, g_worker_dir) != 0) {
            *why = xstrdup("could not move the new worker into place");
            rc = -1;
        }
        plat_rmtree(old);
    } else {
        plat_rmtree(fresh);
    }
    free(fresh);
    free(old);
    return rc;
}

/* Runs one claimed job in the worker. */
static void run_job(int ctl, const jnode *job, int resumed) {
    const char *id = json_text(json_get(job, "id"));
    const char *kind = json_text(json_get(job, "kind"));
    if (!id) return;
    LI("claimed %s (%s) from %s%s", id, kind ? kind : "?", g_ctl_id[ctl], resumed ? " (resumed)" : "");
    sbuf f;
    sb_init(&f);
    sb_append(&f, "{\"controller\":{\"id\":");
    sb_json_str(&f, g_ctl_id[ctl]);
    sb_append(&f, ",\"url\":");
    sb_json_str(&f, g_ctl_url[ctl]);
    sb_append(&f, "},\"job\":");
    json_write(&f, job);
    sb_appendf(&f, ",\"resumed\":%s}", resumed ? "true" : "false");
    char name[200];
    snprintf(name, sizeof name, "claimed-%s.json", id);
    char *file = join(g_work, name);
    write_all(file, sb_str(&f));
    sb_free(&f);
    snprintf(name, sizeof name, "claimed-%s.json.done", id);
    char *done = join(g_work, name);
    plat_remove(done);
    snprintf(name, sizeof name, "worker-%s.out", id);
    char *outp = join(g_work, name);

    int n = 0;
    char **base = worker_argv(&n);
    char *argv[24];
    int k = 0;
    for (int i = 0; i < n; i++) argv[k++] = base[i];
    argv[k++] = "run";
    argv[k++] = "--config";
    argv[k++] = g_config_path;
    argv[k++] = "--job";
    argv[k++] = file;
    argv[k] = NULL;
    int rc = plat_run(argv, NULL, outp, 0, g_tmp);
    free_argv(base);
    if (!plat_exists(done)) {
        /* The worker crashed or could not start: report it so the job does not hang. */
        char *tail = tail_of(outp, 3000);
        LE("worker for %s ended with code %d without reporting: %s", id, rc, tail);
        sbuf b;
        sb_init(&b);
        char err[200];
        snprintf(err, sizeof err, "worker exited with code %d", rc);
        sb_append(&b, "{\"state\":\"failed\",\"result\":{\"error\":");
        sb_json_str(&b, err);
        sb_append(&b, ",\"trace\":");
        sb_json_str(&b, tail);
        sb_append(&b, "},\"summary\":");
        char summary[300];
        snprintf(summary, sizeof summary, "실패: 작업 프로그램이 비정상 종료했습니다 (코드 %d). PC의 work\\worker-%s.out을 확인하세요.", rc, id);
        sb_json_str(&b, summary);
        sb_append(&b, "}");
        char path[256];
        snprintf(path, sizeof path, "/api/v1/jobs/%s/complete", id);
        api(ctl, "POST", path, sb_str(&b), NULL);
        sb_free(&b);
        free(tail);
    } else {
        LI("job %s finished (worker exit %d)", id, rc);
        plat_remove(done);
        plat_remove(file);
        if (rc == 0) plat_remove(outp);
    }
    free(file);
    free(done);
    free(outp);
}

/* Claims and runs up to max_jobs jobs; returns how many ran. */
static int drain(int opportunistic, int max_jobs) {
    int done = 0;
    while (done < max_jobs) {
        int ran = 0;
        for (int i = 0; i < g_nctl && !ran; i++) {
            sbuf b;
            sb_init(&b);
            sb_append(&b, "{\"host\":");
            sb_json_str(&b, g_host);
            sb_appendf(&b, ",\"opportunistic\":%s,\"kinds\":null}", opportunistic ? "true" : "false");
            jnode *r = NULL;
            int st = api(i, "POST", "/api/v1/jobs/claim", sb_str(&b), &r);
            sb_free(&b);
            jnode *job = r ? json_get(r, "job") : NULL;
            if (st == 200 && job && job->type == J_OBJ) {
                run_job(i, job, json_truthy(json_get(r, "resumed")));
                ran = 1;
            }
            json_free(r);
        }
        if (!ran) break;
        done++;
        opportunistic = 1; /* the PC is up anyway: take whatever else is queued */
    }
    return done;
}

/* ------------------------------------------------------------------ after the jobs */
static void after_jobs(void) {
    const char *action = toml_str(&CFG, "agent.after_job", "shutdown");
    int delay = (int)toml_num(&CFG, "agent.shutdown_delay_s", 120);
    char d[32];
    snprintf(d, sizeof d, "%d", delay);
#ifdef _WIN32
    char *sys = plat_getenv("SystemRoot");
    char shutdown_exe[600], bcdedit[600];
    snprintf(shutdown_exe, sizeof shutdown_exe, "%s\\System32\\shutdown.exe", sys ? sys : "C:\\Windows");
    snprintf(bcdedit, sizeof bcdedit, "%s\\System32\\bcdedit.exe", sys ? sys : "C:\\Windows");
    free(sys);
    if (strcmp(action, "reboot_linux") == 0) {
        const char *pattern = toml_str(&CFG, "agent.linux_entry_pattern", "ubuntu|debian|fedora|linux|grub");
        char *argv[] = {bcdedit, "/enum", "firmware", NULL};
        char *out = NULL;
        int rc = run_out(argv, NULL, 60, &out);
        char guid[64] = "", current[64] = "";
        for (char *line = strtok(rc == 0 ? out : (char *)"", "\r\n"); line && !guid[0]; line = strtok(NULL, "\r\n")) {
            if (strncmp(line, "identifier", 10) == 0) {
                char *b = strchr(line, '{');
                if (b) snprintf(current, sizeof current, "%.*s", (int)strcspn(b, "}") + 1, b);
            } else if (strncmp(line, "description", 11) == 0 && current[0]) {
                char low[512];
                size_t j = 0;
                for (const char *s = line + 11; *s && j + 1 < sizeof low; s++) low[j++] = (char)((*s >= 'A' && *s <= 'Z') ? *s + 32 : *s);
                low[j] = '\0';
                const char *s = pattern;
                while (*s && !guid[0]) {
                    size_t len = strcspn(s, "|");
                    char alt[128];
                    size_t m = len < sizeof alt - 1 ? len : sizeof alt - 1;
                    for (size_t q = 0; q < m; q++) alt[q] = (char)((s[q] >= 'A' && s[q] <= 'Z') ? s[q] + 32 : s[q]);
                    alt[m] = '\0';
                    if (m && strstr(low, alt)) snprintf(guid, sizeof guid, "%s", current);
                    s += len + (s[len] ? 1 : 0);
                }
            }
        }
        free(out);
        if (guid[0]) {
            char *set[] = {bcdedit, "/set", "{fwbootmgr}", "bootsequence", guid, NULL};
            if (run_out(set, NULL, 60, NULL) == 0) {
                char *rb[] = {shutdown_exe, "/r", "/t", d, "/c", "CS2 Mod Manager: back to Linux", NULL};
                run_out(rb, NULL, 30, NULL);
                LI("rebooting to %s in %ds", guid, delay);
                return;
            }
        }
        LW("could not set the next boot to Linux; shutting down instead");
        action = "shutdown";
    }
    if (strcmp(action, "shutdown") == 0) {
        LI("all jobs done; shutting down in %ds (cancel: shutdown /a)", delay);
        char *argv[] = {shutdown_exe, "/s", "/t", d, "/c", "CS2 Mod Manager: job finished", NULL};
        run_out(argv, NULL, 30, NULL);
    }
#else
    LI("after_job = %s (not acted on outside Windows)", action);
#endif
}

static int watch(void) {
    double idle_needed = toml_num(&CFG, "agent.only_when_idle_minutes", 15) * 60;
    double every = toml_num(&CFG, "agent.poll_minutes", 5) * 60;
    const char *game = toml_str(&CFG, "game.process_name", "Cities2.exe");
    LI("watching for jobs while the PC is idle");
    for (;;) {
        if (plat_idle_seconds() >= idle_needed && !plat_process_running(game)) drain(1, 3);
        plat_sleep(every);
    }
    return 0;
}

static int mode_boot(void) {
    double boot = plat_boot_time();
    double deadline = plat_now() + toml_num(&CFG, "agent.network_wait_seconds", 300);
    char job[256] = "";
    int windows = 0;
    while (plat_now() < deadline) {
        windows = boot_decision(boot, job, sizeof job);
        if (windows || reachable()) break;
        plat_sleep(15);
    }
    if (!windows) {
        LI("this boot was not for a job; nothing to do");
        if (toml_bool(&CFG, "agent.watch_after_manual_boot", 0)) return watch();
        return 0;
    }
    LI("woken for job %s", job);
    int n = drain(0, 10);
    if (n == 0) {
        /* The job may have been claimed already or the controller restarted; try once more. */
        plat_sleep(30);
        n = drain(1, 10);
    }
    if (n == 0) {
        /* Nothing was there after all: the PC may be on for the owner, so never shut it down. */
        LI("no job to take; leaving the PC as it is");
        if (toml_bool(&CFG, "agent.watch_after_manual_boot", 0)) return watch();
        return 0;
    }
    after_jobs();
    return 0;
}

/* ------------------------------------------------------------------ self-update */
static int git(const char *repo, const char *a1, const char *a2, const char *a3, const char *a4, char **out) {
    char *argv[] = {"git", "-C", (char *)repo, (char *)a1, (char *)a2, (char *)a3, (char *)a4, NULL};
    return run_out(argv, NULL, 600, out);
}

static void trim(char *s) {
    size_t n = strlen(s);
    while (n && (s[n - 1] == '\n' || s[n - 1] == '\r' || s[n - 1] == ' ')) s[--n] = '\0';
}

static int same_file(const char *a, const char *b) {
    size_t la = 0, lb = 0;
    char *x = read_all(a, &la), *y = read_all(b, &lb);
    int same = x && y && la == lb && memcmp(x, y, la) == 0;
    free(x);
    free(y);
    return same;
}

/* Pulls the tool (fast-forward only), rebuilds the worker, and replaces this program when the
 * repository has a new one. Returns 1 when a new copy of the agent was started (exit now). */
static int self_update(int argc, char **argv) {
    char *repo = cfg_path("update.repo_dir", NULL);
    if (!repo) repo = xstrdup(g_workspace);
    const char *branch = toml_str(&CFG, "update.branch", "main");
    char *old = NULL, *neu = NULL, *out = NULL;
    git(repo, "rev-parse", "HEAD", NULL, NULL, &old);
    trim(old);
    int changed = 0;
    if (git(repo, "fetch", "origin", branch, NULL, &out) != 0) {
        LW("tool update: fetch failed: %s", out);
    } else if (git(repo, "rev-parse", "FETCH_HEAD", NULL, NULL, &neu) == 0) {
        trim(neu);
        if (strcmp(old, neu) != 0) {
            if (git(repo, "merge-base", "--is-ancestor", "HEAD", "FETCH_HEAD", NULL) == 0 &&
                git(repo, "merge", "--ff-only", "-q", "FETCH_HEAD", NULL) == 0) {
                changed = 1;
                LI("tool updated %.10s -> %.10s", old, neu);
            } else {
                LW("tool update: %s is not a fast-forward of the local checkout; left alone", branch);
            }
        }
    }
    free(out);
    out = NULL;
    int has_worker_cmd = toml_find(&CFG, "agent.worker_cmd") != NULL;
    char *wexe = join(g_worker_dir, "cs2mmt-worker" EXE_SUFFIX);
    if (!has_worker_cmd && (changed || !plat_exists(wexe))) {
        char *why = NULL;
        if (install_worker(repo, &why) != 0) {
            LE("worker build failed: %s", why ? why : "?");
            if (changed) {
                git(repo, "reset", "--hard", "-q", old, NULL);
                notify("PC 에이전트 도구 업데이트 문제: 새 버전을 빌드하지 못해 이전 버전으로 되돌렸습니다.", "warning");
                char *again = NULL;
                if (!plat_exists(wexe) && install_worker(repo, &again) != 0) LE("worker rebuild failed: %s", again ? again : "?");
                free(again);
            }
        }
        free(why);
    }
    free(wexe);
    int restarted = 0;
#ifdef _WIN32
    char *self = plat_self_path();
    char *bin = join(repo, "winagent\\bin\\cs2mmt-agent.exe");
    if (plat_exists(bin) && !same_file(self, bin)) {
        char *moved = (char *)malloc(strlen(self) + 8);
        sprintf(moved, "%s.old", self);
        plat_remove(moved);
        if (plat_rename(self, moved) == 0) {
            /* copy the new launcher into place */
            size_t len = 0;
            char *data = read_all(bin, &len);
            FILE *f = data ? plat_fopen(self, "wb") : NULL;
            if (f) {
                fwrite(data, 1, len, f);
                fclose(f);
                char *nargv[40];
                int k = 0;
                nargv[k++] = self;
                for (int i = 1; i < argc && k < 36; i++) nargv[k++] = argv[i];
                nargv[k++] = "--no-update";
                nargv[k] = NULL;
                plat_release_instance();
                if (plat_spawn_detached(nargv) == 0) {
                    LI("new agent version installed; restarted");
                    restarted = 1;
                }
            } else {
                plat_rename(moved, self);
            }
            free(data);
        }
        free(moved);
    }
    free(bin);
    free(self);
#else
    (void)argc;
    (void)argv;
    (void)same_file;
#endif
    free(old);
    free(neu);
    free(repo);
    return restarted;
}

/* ------------------------------------------------------------------ main */
static int load_config(const char *path) {
    char err[300];
    g_config_path = plat_abspath(path);
    g_config_dir = xstrdup(g_config_path);
    char *s1 = strrchr(g_config_dir, '/'), *s2 = strrchr(g_config_dir, '\\');
    char *sl = s1 > s2 ? s1 : s2;
    if (sl) *sl = '\0';
    char *text = read_all(g_config_path, NULL);
    if (!text) {
        fprintf(stderr, "cannot read %s\n", g_config_path);
        return -1;
    }
    if (toml_parse(&CFG, text, err, sizeof err) != 0) {
        fprintf(stderr, "%s: %s\n", g_config_path, err);
        free(text);
        return -1;
    }
    free(text);
    char *secrets = cfg_path("secrets_file", NULL);
    if (secrets) {
        char *st = read_all(secrets, NULL);
        if (st && toml_parse(&CFG, st, err, sizeof err) != 0) fprintf(stderr, "%s: %s\n", secrets, err);
        free(st);
        free(secrets);
    }
    return 0;
}

int main(int argc, char **argv) {
    plat_get_args(&argc, &argv);
    const char *config = "config/agent.toml", *mode = "boot";
    int no_update = 0;
    for (int i = 1; i < argc; i++) {
        if (strcmp(argv[i], "--config") == 0 && i + 1 < argc) config = argv[++i];
        else if (strcmp(argv[i], "--mode") == 0 && i + 1 < argc) mode = argv[++i];
        else if (strcmp(argv[i], "--no-update") == 0) no_update = 1;
        else if (strcmp(argv[i], "--version") == 0) {
            printf("cs2mmt-agent " VERSION "\n");
            return 0;
        }
    }
    if (load_config(config) != 0) return 2;
    g_workspace = cfg_path("agent.workspace", ".");
    g_work = cfg_path("agent.work_dir", NULL);
    if (!g_work) g_work = join(g_workspace, "work");
    plat_mkdirs(g_work);
    g_tmp = join(g_work, "tmp");
    plat_mkdirs(g_tmp);
    g_log = join(g_work, "agent.log");
    g_token = xstrdup(toml_str(&CFG, "secrets.api_token", ""));
    g_host = xstrdup(toml_str(&CFG, "agent.host_id", "main-pc"));
#ifdef _WIN32
    char *sys = plat_getenv("SystemRoot");
    char curl[600];
    snprintf(curl, sizeof curl, "%s\\System32\\curl.exe", sys ? sys : "C:\\Windows");
    free(sys);
    g_curl = xstrdup(curl);
    char *lad = plat_getenv("LOCALAPPDATA");
    char *base = join(lad ? lad : ".", "cs2mmt");
    free(lad);
    g_worker_dir = join(base, "worker");
    free(base);
    char *self = plat_self_path();
    char *old = (char *)malloc(strlen(self) + 8);
    sprintf(old, "%s.old", self);
    plat_remove(old); /* left by a previous self-update */
    free(old);
    free(self);
#else
    g_curl = xstrdup("curl");
    g_worker_dir = join(g_work, "worker-bin");
#endif
    const char *wd = toml_str(&CFG, "agent.worker_dir", NULL);
    if (wd && *wd) {
        free(g_worker_dir);
        g_worker_dir = resolve_path(wd);
    }
    plat_setenv("GIT_TERMINAL_PROMPT", "0");
    plat_setenv("DOTNET_CLI_TELEMETRY_OPTOUT", "1");
    plat_setenv("DOTNET_NOLOGO", "1");
    if (!*g_token) {
        LE("no api_token in the secrets file");
        return 2;
    }
    g_nctl = toml_count(&CFG, "controllers");
    if (g_nctl > 16) g_nctl = 16;
    for (int i = 0; i < g_nctl; i++) {
        char k[64];
        snprintf(k, sizeof k, "controllers.%d.id", i);
        g_ctl_id[i] = xstrdup(toml_str(&CFG, k, "controller"));
        snprintf(k, sizeof k, "controllers.%d.url", i);
        g_ctl_url[i] = xstrdup(toml_str(&CFG, k, ""));
    }
    if (g_nctl == 0) {
        LE("no [[controllers]] in %s", g_config_path);
        return 2;
    }
    char *lock = join(g_work, "agent.lock");
    if (plat_single_instance(lock) != 0) {
        LI("another agent is already running");
        free(lock);
        return 0;
    }
    free(lock);
    LI("agent %s started (mode %s)", VERSION, mode);
    if (!no_update && toml_bool(&CFG, "update.auto", 1)) {
        if (self_update(argc, argv)) return 0;
    } else if (!toml_find(&CFG, "agent.worker_cmd")) {
        char *wexe = join(g_worker_dir, "cs2mmt-worker" EXE_SUFFIX);
        if (!plat_exists(wexe)) {
            char *why = NULL;
            if (install_worker(g_workspace, &why) != 0) LE("worker build failed: %s", why ? why : "?");
            free(why);
        }
        free(wexe);
    }
    int rc;
    if (strcmp(mode, "once") == 0) rc = drain(1, 1) >= 0 ? 0 : 1;
    else if (strcmp(mode, "watch") == 0) rc = watch();
    else rc = mode_boot();
    plat_release_instance();
    return rc;
}
