/* cs2mmt-linux-switch: the Linux side of the multi-boot PC (plain C, runs as root from systemd).
 *
 *   cs2mmt-linux-switch [--config /etc/cs2mmt/agent-linux.toml] [--watch] [--check]
 *
 * At boot it asks the controllers whether this boot is for a job. If so it sets a one-time boot
 * entry and reboots into Windows:
 *   efibootmgr    the UEFI BootNext variable (Windows Boot Manager), whatever boot loader Linux uses;
 *   grub-reboot   GRUB's one-time default (needs GRUB_DEFAULT=saved);
 *   systemd-boot  bootctl set-oneshot.
 * A boot that is not for a job is left alone, so the owner using Linux is never interrupted.
 * Logged-in users get a message and a grace period to cancel (touch /run/cs2mmt-cancel).
 *
 * --watch  (timer) switch for any waiting job when nobody is using the PC.
 * --check  print how Windows would be booted, without rebooting.
 *
 * Controllers on plain http:// with an IP address are reached over a socket; anything else
 * goes through the curl executable (options on standard input, so the token never shows in
 * the process list). Prints the outcome (rebooting, none, busy, cancelled, ...) on stdout and
 * logs to standard error (the journal). */
#include <arpa/inet.h>
#include <errno.h>
#include <netinet/in.h>
#include <poll.h>
#include <regex.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>

#include "json.h"
#include "plat.h"
#include "toml.h"
#include "util.h"

#define VERSION "1.0"
#define LOOP_GUARD_S (15 * 60)
#define MAX_CTL 16

static tconf CFG;
static char *g_token = "";
static int g_nctl;
static char *g_ctl_id[MAX_CTL], *g_ctl_url[MAX_CTL];
static double g_max_sleep = -1; /* tests: CS2MMT_MAX_SLEEP caps every wait */
static char g_tmp[256] = "/tmp";

/* ------------------------------------------------------------------ helpers */
static char *xstrdup(const char *s) {
    size_t n = strlen(s ? s : "");
    char *o = (char *)malloc(n + 1);
    if (!o) abort();
    memcpy(o, s ? s : "", n + 1);
    return o;
}

static const char *envor(const char *name, const char *def) {
    const char *v = getenv(name);
    return v && *v ? v : def;
}

static void logf_(const char *level, const char *fmt, ...) __attribute__((format(printf, 2, 3)));
static void logf_(const char *level, const char *fmt, ...) {
    char tmp[4096];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(tmp, sizeof tmp, fmt, ap);
    va_end(ap);
    sbuf msg;
    sb_init(&msg);
    const char *p = tmp, *hit;
    if (strlen(g_token) >= 6) {
        while ((hit = strstr(p, g_token)) != NULL) {
            sb_append_n(&msg, p, (size_t)(hit - p));
            sb_append(&msg, "***");
            p = hit + strlen(g_token);
        }
    }
    sb_append(&msg, p);
    fprintf(stderr, "%s cs2mmt.linux: %s\n", level, sb_str(&msg));
    sb_free(&msg);
}
#define LI(...) logf_("INFO", __VA_ARGS__)
#define LW(...) logf_("WARNING", __VA_ARGS__)

static void nap(double s) {
    if (g_max_sleep >= 0 && s > g_max_sleep) s = g_max_sleep;
    plat_sleep(s);
}

static char *read_text(const char *path) {
    FILE *f = fopen(path, "rb");
    if (!f) return NULL;
    sbuf sb;
    sb_init(&sb);
    char buf[65536];
    size_t n;
    while ((n = fread(buf, 1, sizeof buf, f)) > 0) sb_append_n(&sb, buf, n);
    fclose(f);
    return sb_take(&sb);
}

/* Runs a program (searched in PATH) and returns its exit code; output into *out if given. */
static int run(char *const argv[], const char *stdin_data, int timeout_s, char **out) {
    char path[320];
    static unsigned seq;
    snprintf(path, sizeof path, "%s/cs2mmt-ls-%d-%u.out", g_tmp, (int)getpid(), ++seq);
    int rc = plat_run(argv, stdin_data, path, timeout_s, g_tmp);
    if (out) {
        *out = read_text(path);
        if (!*out) *out = xstrdup("");
    }
    unlink(path);
    return rc;
}

static int in_path(const char *name) {
    const char *p = getenv("PATH");
    if (!p) p = "/usr/sbin:/usr/bin:/sbin:/bin";
    char dir[4096];
    while (*p) {
        size_t n = strcspn(p, ":");
        snprintf(dir, sizeof dir, "%.*s/%s", (int)n, p, name);
        if (access(dir, X_OK) == 0) return 1;
        p += n;
        if (*p == ':') p++;
    }
    return 0;
}

static int matches(const char *pattern, const char *text) {
    regex_t rx;
    if (regcomp(&rx, pattern, REG_EXTENDED | REG_ICASE | REG_NOSUB) != 0) return strstr(text, pattern) != NULL;
    int ok = regexec(&rx, text, 0, NULL, 0) == 0;
    regfree(&rx);
    return ok;
}

static double boot_time(void) {
    char *s = read_text("/proc/stat");
    if (s) {
        char *b = strstr(s, "\nbtime ");
        if (b) {
            double v = atof(b + 7);
            free(s);
            return v;
        }
        free(s);
    }
    return plat_boot_time();
}

/* ------------------------------------------------------------------ efibootmgr */
typedef struct {
    char num[5];
    char label[200];
} efi_entry;

static int is_hex4(const char *s) {
    for (int i = 0; i < 4; i++)
        if (!((s[i] >= '0' && s[i] <= '9') || (s[i] >= 'a' && s[i] <= 'f') || (s[i] >= 'A' && s[i] <= 'F'))) return 0;
    return 1;
}

static void upper4(char *dst, const char *src) {
    for (int i = 0; i < 4; i++) dst[i] = (char)((src[i] >= 'a' && src[i] <= 'f') ? src[i] - 32 : src[i]);
    dst[4] = '\0';
}

/* Entries of `efibootmgr` output: "Boot0003* Windows Boot Manager<TAB>HD(...)". */
static int parse_efibootmgr(const char *text, efi_entry *e, int max) {
    int n = 0;
    const char *line = text;
    while (line && *line && n < max) {
        const char *end = strchr(line, '\n');
        size_t len = end ? (size_t)(end - line) : strlen(line);
        if (len > 8 && strncmp(line, "Boot", 4) == 0 && is_hex4(line + 4)) {
            const char *p = line + 8;
            if (*p == '*') p++;
            if (*p == ' ' || *p == '\t') {
                while (*p == ' ') p++;
                size_t rest = len - (size_t)(p - line);
                char lab[400];
                snprintf(lab, sizeof lab, "%.*s", (int)rest, p);
                static const char *cuts[] = {"\t", "  ", " HD(", " PciRoot(", " BBS(", " VenHw(", " FvVol(", " VenMedia("};
                for (size_t c = 0; c < sizeof cuts / sizeof *cuts; c++) {
                    char *hit = strstr(lab, cuts[c]);
                    if (hit) *hit = '\0';
                }
                size_t l = strlen(lab);
                while (l > 0 && (lab[l - 1] == ' ' || lab[l - 1] == '\r')) lab[--l] = '\0';
                if (*lab) {
                    upper4(e[n].num, line + 4);
                    snprintf(e[n].label, sizeof e[n].label, "%s", lab);
                    n++;
                }
            }
        }
        line = end ? end + 1 : NULL;
    }
    return n;
}

static const char *find_entry(const efi_entry *e, int n, const char *pattern) {
    for (int i = 0; i < n; i++)
        if (matches(pattern, e[i].label)) return e[i].num;
    return NULL;
}

/* ------------------------------------------------------------------ GRUB */
/* Title of the first top-level menu entry for Windows (added by os-prober). */
static int grub_windows_entry(char *title, size_t tlen) {
    const char *list = envor("CS2MMT_GRUB_CFGS",
                             "/boot/grub/grub.cfg:/boot/grub2/grub.cfg:/boot/efi/EFI/ubuntu/grub.cfg:/boot/efi/EFI/debian/grub.cfg");
    char path[1024];
    while (*list) {
        size_t n = strcspn(list, ":");
        snprintf(path, sizeof path, "%.*s", (int)n, list);
        list += n;
        if (*list == ':') list++;
        char *text = read_text(path);
        if (!text) continue;
        int depth = 0;
        for (char *line = strtok(text, "\n"); line; line = strtok(NULL, "\n")) {
            while (*line == ' ' || *line == '\t') line++;
            if (depth == 0 && strncmp(line, "menuentry", 9) == 0 && (line[9] == ' ' || line[9] == '\t')) {
                char *q = line + 9;
                while (*q == ' ' || *q == '\t') q++;
                if (*q == '\'' || *q == '"') {
                    char *close = strchr(q + 1, *q);
                    if (close && close > q + 1) {
                        *close = '\0';
                        if (matches("windows", q + 1)) {
                            snprintf(title, tlen, "%s", q + 1);
                            free(text);
                            return 1;
                        }
                        *close = *q;
                    }
                }
            }
            for (char *c = line; *c; c++) depth += *c == '{' ? 1 : *c == '}' ? -1 : 0;
            if (depth < 0) depth = 0;
        }
        free(text);
    }
    return 0;
}

/* 1 when /etc/default/grub has GRUB_DEFAULT=saved, 0 when it has something else, -1 unknown. */
static int grub_default_is_saved(void) {
    char *text = read_text(envor("CS2MMT_DEFAULT_GRUB", "/etc/default/grub"));
    if (!text) return -1;
    int found = 0, saved = 0;
    for (char *line = strtok(text, "\n"); line; line = strtok(NULL, "\n")) {
        while (*line == ' ' || *line == '\t') line++;
        if (strncmp(line, "GRUB_DEFAULT=", 13) != 0) continue;
        char *v = line + 13;
        if (*v == '"' || *v == '\'') v++;
        size_t n = strcspn(v, "\"' \t\r");
        found = 1;
        saved = n == 5 && strncmp(v, "saved", 5) == 0;
    }
    free(text);
    return found ? saved : 0;
}

/* ------------------------------------------------------------------ choosing the method */
typedef struct {
    char method[32];
    char target[256];
    sbuf notes; /* one note per line */
} plan;

/* 0 and *p filled, or -1 with the reason in *p->notes. */
static int detect_method(plan *p) {
    sb_init(&p->notes);
    sbuf notes;
    sb_init(&notes);
    if (plat_is_dir(envor("CS2MMT_EFI_DIR", "/sys/firmware/efi"))) {
        char *argv[] = {"efibootmgr", NULL}, *out = NULL;
        if (run(argv, NULL, 30, &out) == 0) {
            efi_entry e[64];
            int n = parse_efibootmgr(out, e, 64);
            const char *num = find_entry(e, n, "Windows Boot Manager");
            if (num) {
                snprintf(p->method, sizeof p->method, "efibootmgr");
                snprintf(p->target, sizeof p->target, "Windows Boot Manager");
                sb_appendf(&p->notes, "UEFI 항목 Boot%s 'Windows Boot Manager' 사용\n", num);
                free(out);
                sb_free(&notes);
                return 0;
            }
            sb_append(&notes, "UEFI 부팅이지만 Windows Boot Manager 항목이 없습니다 (");
            for (int i = 0; i < n; i++) sb_appendf(&notes, "%s%s", i ? ", " : "", e[i].label);
            sb_append(&notes, ")\n");
        } else {
            sb_append(&notes, "efibootmgr 실행 실패 (설치: apt install efibootmgr)\n");
        }
        free(out);
    } else {
        sb_append(&notes, "레거시 BIOS 부팅입니다 (UEFI 아님)\n");
    }
    char title[256];
    if (grub_windows_entry(title, sizeof title)) {
        snprintf(p->method, sizeof p->method, "%s", in_path("grub2-reboot") && !in_path("grub-reboot") ? "grub2-reboot" : "grub-reboot");
        snprintf(p->target, sizeof p->target, "%s", title);
        sb_append(&p->notes, sb_str(&notes));
        if (grub_default_is_saved() == 0)
            sb_append(&p->notes, "주의: /etc/default/grub이 GRUB_DEFAULT=saved가 아니라 grub-reboot가 동작하지 않을 수 있습니다. "
                                 "GRUB_DEFAULT=saved로 바꾸고 sudo update-grub 하세요 (평소 기본값은 grub-set-default 0으로 리눅스 유지)\n");
        sb_appendf(&p->notes, "GRUB 메뉴 항목 '%s' 사용\n", title);
        sb_free(&notes);
        return 0;
    }
    size_t l = notes.len;
    while (l > 0 && notes.buf[l - 1] == '\n') notes.buf[--l] = '\0';
    for (char *c = notes.buf; c && *c; c++)
        if (*c == '\n') *c = ';';
    sb_appendf(&p->notes, "Windows로 부팅할 방법을 찾지 못했습니다: %s. GRUB 메뉴에 Windows가 보이도록 "
                          "/etc/default/grub에 GRUB_DISABLE_OS_PROBER=false를 넣고 sudo update-grub 하세요.",
               notes.buf ? notes.buf : "");
    sb_free(&notes);
    return -1;
}

/* Sets the one-time boot entry; 0 and a description in how, or -1 and the error in how. */
static int set_next_boot(const char *method_in, const char *target_in, char *how, size_t hlen) {
    char method[32], target[256];
    snprintf(method, sizeof method, "%s", method_in);
    snprintf(target, sizeof target, "%s", target_in);
    if (strcmp(method, "auto") == 0) {
        plan p;
        int rc = detect_method(&p);
        if (rc != 0) {
            snprintf(how, hlen, "%s", sb_str(&p.notes));
            sb_free(&p.notes);
            return -1;
        }
        snprintf(method, sizeof method, "%s", p.method);
        if (strcmp(p.method, "efibootmgr") != 0 || !*target) snprintf(target, sizeof target, "%s", p.target);
        sb_free(&p.notes);
    }
    if (strcmp(method, "efibootmgr") == 0) {
        char *argv[] = {"efibootmgr", NULL}, *out = NULL;
        if (run(argv, NULL, 30, &out) != 0) {
            snprintf(how, hlen, "efibootmgr failed: %.300s", out);
            free(out);
            return -1;
        }
        efi_entry e[64];
        int n = parse_efibootmgr(out, e, 64);
        free(out);
        const char *num = find_entry(e, n, *target ? target : "Windows Boot Manager");
        if (!num) {
            sbuf l;
            sb_init(&l);
            for (int i = 0; i < n; i++) sb_appendf(&l, "%s%s %s", i ? ", " : "", e[i].num, e[i].label);
            snprintf(how, hlen, "no UEFI entry matches '%s'; entries: %s", target, sb_str(&l));
            sb_free(&l);
            return -1;
        }
        char nb[5];
        snprintf(nb, sizeof nb, "%s", num);
        char *argv2[] = {"efibootmgr", "--bootnext", nb, NULL};
        if (run(argv2, NULL, 30, &out) != 0) {
            snprintf(how, hlen, "efibootmgr --bootnext %s failed: %.300s", nb, out);
            free(out);
            return -1;
        }
        free(out);
        snprintf(how, hlen, "BootNext=%s", nb);
        return 0;
    }
    if (strcmp(method, "grub-reboot") == 0 || strcmp(method, "grub2-reboot") == 0) {
        char *argv[] = {method, target, NULL}, *out = NULL;
        int rc = run(argv, NULL, 30, &out);
        if (rc != 0) snprintf(how, hlen, "%s failed: %.300s", method, out);
        else snprintf(how, hlen, "%s %s", method, target);
        free(out);
        return rc == 0 ? 0 : -1;
    }
    if (strcmp(method, "systemd-boot") == 0) {
        char *argv[] = {"bootctl", "set-oneshot", target, NULL}, *out = NULL;
        int rc = run(argv, NULL, 30, &out);
        if (rc != 0) snprintf(how, hlen, "bootctl failed: %.300s", out);
        else snprintf(how, hlen, "oneshot %s", target);
        free(out);
        return rc == 0 ? 0 : -1;
    }
    snprintf(how, hlen, "unknown boot switch method '%s'", method);
    return -1;
}

/* ------------------------------------------------------------------ users */
/* True when someone is logged in and not idle (greeters are ignored). */
static int user_sessions_active(void) {
    char *argv[] = {"loginctl", "list-sessions", "--no-legend", NULL}, *out = NULL;
    if (run(argv, NULL, 15, &out) != 0) {
        free(out);
        return 1; /* cannot tell: assume someone is there */
    }
    int active = 0;
    char *save = NULL;
    for (char *line = strtok_r(out, "\n", &save); line && !active; line = strtok_r(NULL, "\n", &save)) {
        while (*line == ' ') line++;
        char sid[64];
        if (sscanf(line, "%63s", sid) != 1) continue;
        char *a2[] = {"loginctl", "show-session", sid, "-p", "Class", "-p", "State", "-p", "IdleHint", NULL}, *info = NULL;
        run(a2, NULL, 15, &info);
        int user = 0, state = 0, idle = 0;
        char *s2 = NULL;
        for (char *l = strtok_r(info, "\n", &s2); l; l = strtok_r(NULL, "\n", &s2)) {
            l[strcspn(l, "\r")] = '\0';
            if (strcmp(l, "Class=user") == 0) user = 1;
            else if (strcmp(l, "State=active") == 0 || strcmp(l, "State=online") == 0) state = 1;
            else if (strcmp(l, "IdleHint=yes") == 0) idle = 1;
        }
        if (user && state && !idle) active = 1;
        free(info);
    }
    free(out);
    return active;
}

static void wall(const char *message) {
    char *argv[] = {"wall", (char *)message, NULL};
    run(argv, NULL, 10, NULL);
}

/* ------------------------------------------------------------------ controller API */
static void curl_quote(sbuf *sb, const char *s) {
    sb_append(sb, "\"");
    for (; s && *s; s++) {
        if (*s == '"' || *s == '\\') sb_appendf(sb, "\\%c", *s);
        else if (*s == '\n') sb_append(sb, "\\n");
        else sb_append_n(sb, s, 1);
    }
    sb_append(sb, "\"");
}

/* GET over a plain socket for http://<IPv4>[:port]; -2 when the URL needs curl. */
static int http_get_socket(const char *url, char **body) {
    if (strncmp(url, "http://", 7) != 0) return -2;
    const char *h = url + 7;
    size_t hl = strcspn(h, ":/");
    char host[64];
    if (hl == 0 || hl >= sizeof host) return -2;
    snprintf(host, sizeof host, "%.*s", (int)hl, h);
    struct sockaddr_in sa;
    memset(&sa, 0, sizeof sa);
    sa.sin_family = AF_INET;
    if (inet_pton(AF_INET, host, &sa.sin_addr) != 1) return -2;
    const char *p = h + hl;
    int port = 80;
    if (*p == ':') port = atoi(++p);
    p = strchr(p, '/');
    const char *path = p ? p : "/";
    sa.sin_port = htons((unsigned short)port);
    int fd = socket(AF_INET, SOCK_STREAM, 0);
    if (fd < 0) return 0;
    struct timeval tv = {10, 0};
    setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, sizeof tv);
    setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, sizeof tv);
    if (connect(fd, (struct sockaddr *)&sa, sizeof sa) != 0) {
        close(fd);
        return 0;
    }
    sbuf req;
    sb_init(&req);
    sb_appendf(&req, "GET %s HTTP/1.0\r\nHost: %s:%d\r\nAuthorization: Bearer %s\r\nUser-Agent: CS2ModManagementTool-linux/" VERSION
                     "\r\nConnection: close\r\n\r\n", path, host, port, g_token);
    size_t off = 0;
    while (off < req.len) {
        ssize_t w = send(fd, req.buf + off, req.len - off, 0);
        if (w <= 0) break;
        off += (size_t)w;
    }
    sb_free(&req);
    sbuf resp;
    sb_init(&resp);
    char buf[8192];
    ssize_t n;
    while ((n = recv(fd, buf, sizeof buf, 0)) > 0 && resp.len < 4 * 1024 * 1024) sb_append_n(&resp, buf, (size_t)n);
    close(fd);
    int status = 0;
    if (resp.buf && sscanf(resp.buf, "HTTP/%*s %d", &status) == 1) {
        char *b = strstr(resp.buf, "\r\n\r\n");
        *body = xstrdup(b ? b + 4 : "");
    }
    sb_free(&resp);
    return status;
}

static int http_get_curl(const char *url, char **body) {
    sbuf cfg;
    sb_init(&cfg);
    sb_append(&cfg, "url = ");
    curl_quote(&cfg, url);
    sb_append(&cfg, "\nmax-time = 20\nconnect-timeout = 10\nnoproxy = \"*\"\nsilent\nshow-error\nheader = ");
    sbuf auth;
    sb_init(&auth);
    sb_appendf(&auth, "Authorization: Bearer %s", g_token);
    curl_quote(&cfg, sb_str(&auth));
    sb_free(&auth);
    sb_append(&cfg, "\nheader = \"User-Agent: CS2ModManagementTool-linux/" VERSION "\"\nwrite-out = \"\\n%{http_code}\"\n");
    char *argv[] = {"curl", "-K", "-", NULL}, *out = NULL;
    int rc = run(argv, sb_str(&cfg), 40, &out);
    sb_free(&cfg);
    int status = 0;
    char *nl = strrchr(out, '\n');
    if (rc == 0 && nl) {
        status = atoi(nl + 1);
        *nl = '\0';
        *body = xstrdup(out);
    }
    free(out);
    return status;
}

/* HTTP status (0: unreachable) and the parsed JSON body. */
static int api_get(int ctl, const char *path, jnode **out) {
    *out = NULL;
    char url[2048];
    const char *base = g_ctl_url[ctl];
    size_t bl = strlen(base);
    while (bl > 0 && base[bl - 1] == '/') bl--;
    snprintf(url, sizeof url, "%.*s%s", (int)bl, base, path);
    char *body = NULL;
    int st = http_get_socket(url, &body);
    if (st == -2) st = http_get_curl(url, &body);
    if (st == 0) LI("GET %s on %s: unreachable", path, g_ctl_id[ctl]);
    if (body && *body) {
        char err[200];
        *out = json_parse(body, strlen(body), err, sizeof err);
    }
    free(body);
    return st;
}

typedef struct {
    int windows;
    char job[128];
    int unattended; /* -1 unknown, else every controller that said so agreed */
} decision;

static decision boot_decision(double bt, int force) {
    decision d = {0, "", -1};
    char path[160];
    snprintf(path, sizeof path, "/api/v1/boot-decision?boot_time=%lld%s", (long long)bt, force ? "&force=1" : "");
    for (int i = 0; i < g_nctl; i++) {
        jnode *r = NULL;
        int st = api_get(i, path, &r);
        if (st == 200 && r) {
            const char *a = json_text(json_get(r, "action"));
            if (a && strcmp(a, "windows") == 0) {
                d.windows = 1;
                const char *j = json_text(json_get(r, "job_id"));
                snprintf(d.job, sizeof d.job, "%s", j ? j : "");
                json_free(r);
                return d;
            }
            jnode *u = json_get(r, "unattended");
            if (u) d.unattended = (d.unattended == -1 ? 1 : d.unattended) && json_truthy(u);
        }
        json_free(r);
    }
    return d;
}

/* ------------------------------------------------------------------ loop guard */
static int switched_recently(const char *state_file, const char *job, double now) {
    if (!*job) return 0;
    char *text = read_text(state_file);
    if (!text) return 0;
    char err[100];
    jnode *r = json_parse(text, strlen(text), err, sizeof err);
    free(text);
    int yes = 0;
    if (r) {
        const char *j = json_text(json_get(r, "job"));
        jnode *at = json_get(r, "at");
        double t = at && at->type == J_NUM ? at->num : 0;
        yes = j && strcmp(j, job) == 0 && now - t >= 0 && now - t < LOOP_GUARD_S;
        json_free(r);
    }
    return yes;
}

static void remember_switch(const char *state_dir, const char *state_file, const char *job, double now) {
    plat_mkdirs(state_dir);
    sbuf b;
    sb_init(&b);
    sb_append(&b, "{\"job\": ");
    sb_json_str(&b, job);
    sb_appendf(&b, ", \"at\": %.3f}", now);
    FILE *f = fopen(state_file, "wb");
    if (f) {
        fputs(sb_str(&b), f);
        fclose(f);
    } else {
        LW("could not write %s: %s", state_file, strerror(errno));
    }
    sb_free(&b);
}

/* ------------------------------------------------------------------ main flows */
static const char *run_boot_switch(int watch) {
    const char *method = toml_str(&CFG, "linux.method", "auto");
    const char *target = toml_str(&CFG, "linux.target", "Windows Boot Manager");
    int grace = (int)toml_num(&CFG, "linux.grace_seconds", 60);
    int wait_network = (int)toml_num(&CFG, "linux.network_wait_seconds", 300);
    int idle_shutdown = (int)toml_num(&CFG, "linux.idle_shutdown_minutes", 0);
    const char *cancel = envor("CS2MMT_CANCEL_FILE", "/run/cs2mmt-cancel");
    double bt = boot_time();
    double deadline = plat_now() + (watch ? 0 : wait_network);
    decision d;
    for (;;) {
        d = boot_decision(bt, watch);
        if (d.windows || plat_now() >= deadline) break;
        nap(20);
    }
    if (d.windows) {
        if (watch && user_sessions_active()) {
            LI("job %s waiting, but someone is using this PC; not switching", d.job);
            return "busy";
        }
        if (plat_exists(cancel)) return "cancelled";
        const char *state_dir = toml_str(&CFG, "linux.state_dir", "/var/lib/cs2mmt");
        char state_file[1024];
        snprintf(state_file, sizeof state_file, "%s/last-switch.json", state_dir);
        if (switched_recently(state_file, d.job, plat_now())) {
            /* Windows came back to Linux right after a switch for the same job: do not loop. */
            LW("already switched to Windows for job %s a few minutes ago; not switching again", d.job);
            return "loop-guard";
        }
        char msg[600];
        snprintf(msg, sizeof msg, "CS2 Mod Manager: rebooting into Windows in %ds for job %s. Cancel: sudo touch %s", grace, d.job, cancel);
        wall(msg);
        for (int waited = 0; waited < grace; waited += 5) {
            if (plat_exists(cancel)) {
                LI("cancelled by %s", cancel);
                return "cancelled";
            }
            nap(5);
        }
        char how[1200];
        if (set_next_boot(method, target, how, sizeof how) != 0) {
            LW("could not set the next boot: %s", how);
            return "error";
        }
        remember_switch(state_dir, state_file, d.job, plat_now());
        LI("switching to Windows (%s) for job %s", how, d.job);
        char *argv[] = {"systemctl", "reboot", NULL};
        run(argv, NULL, 30, NULL);
        return "rebooting";
    }
    if (!watch && idle_shutdown > 0 && d.unattended == 1) {
        /* A boot nobody asked for (power restored): power off again once it is clear nobody is
         * using the PC, so Wake-on-LAN is armed for next time. */
        double left = idle_shutdown * 60.0 - (plat_now() - bt);
        if (left > 0) nap(left);
        if (!user_sessions_active() && !plat_exists(cancel)) {
            LI("unattended boot without a job and nobody logged in: powering off");
            char *argv[] = {"systemctl", "poweroff", NULL};
            run(argv, NULL, 30, NULL);
            return "poweroff";
        }
    }
    return "none";
}

static int describe(void) {
    const char *method = toml_str(&CFG, "linux.method", "auto");
    printf("설정된 방식: %s\n", method);
    plan p;
    if (detect_method(&p) == 0) {
        printf("감지 결과: %s → '%s'\n", p.method, p.target);
        char *notes = xstrdup(sb_str(&p.notes));
        for (char *l = strtok(notes, "\n"); l; l = strtok(NULL, "\n")) printf("  - %s\n", l);
        free(notes);
        if (strcmp(method, "auto") != 0 && strcmp(method, p.method) != 0)
            printf("  (설정은 %s입니다. 감지 결과와 다르면 auto로 두는 것을 권장합니다)\n", method);
    } else {
        printf("감지 실패: %s\n", sb_str(&p.notes));
    }
    sb_free(&p.notes);
    sbuf ok;
    sb_init(&ok);
    for (int i = 0; i < g_nctl; i++) {
        jnode *r = NULL;
        if (api_get(i, "/api/v1/health", &r) == 200) sb_appendf(&ok, "%s%s", ok.len ? ", " : "", g_ctl_id[i]);
        json_free(r);
    }
    printf("컨트롤러 응답: %s\n", ok.len ? sb_str(&ok) : "없음");
    sb_free(&ok);
    decision d = boot_decision(boot_time(), 0);
    printf("지금 부팅했다면: %s\n", d.windows ? "windows" : "none");
    return 0;
}

static int load_config(const char *path) {
    char err[300];
    char *text = read_text(path);
    if (!text) {
        fprintf(stderr, "cannot read %s: %s\n", path, strerror(errno));
        return -1;
    }
    int rc = toml_parse(&CFG, text, err, sizeof err);
    free(text);
    if (rc != 0) {
        fprintf(stderr, "%s: %s\n", path, err);
        return -1;
    }
    g_token = xstrdup(toml_str(&CFG, "secrets.api_token", ""));
    g_nctl = toml_count(&CFG, "controllers");
    if (g_nctl > MAX_CTL) g_nctl = MAX_CTL;
    for (int i = 0; i < g_nctl; i++) {
        char k[64];
        snprintf(k, sizeof k, "controllers.%d.id", i);
        g_ctl_id[i] = xstrdup(toml_str(&CFG, k, "controller"));
        snprintf(k, sizeof k, "controllers.%d.url", i);
        g_ctl_url[i] = xstrdup(toml_str(&CFG, k, ""));
    }
    if (!*g_token) {
        fprintf(stderr, "%s: secrets.api_token is missing\n", path);
        return -1;
    }
    if (g_nctl == 0) {
        fprintf(stderr, "%s: no [[controllers]]\n", path);
        return -1;
    }
    return 0;
}

int main(int argc, char **argv) {
    const char *config = "/etc/cs2mmt/agent-linux.toml";
    int watch = 0, check = 0;
    for (int i = 1; i < argc; i++) {
        if (strcmp(argv[i], "--config") == 0 && i + 1 < argc) config = argv[++i];
        else if (strcmp(argv[i], "--watch") == 0) watch = 1;
        else if (strcmp(argv[i], "--check") == 0) check = 1;
        else if (strcmp(argv[i], "--version") == 0) {
            printf("cs2mmt-linux-switch " VERSION "\n");
            return 0;
        } else {
            fprintf(stderr, "usage: cs2mmt-linux-switch [--config FILE] [--watch] [--check]\n");
            return 2;
        }
    }
    const char *ms = getenv("CS2MMT_MAX_SLEEP");
    if (ms && *ms) g_max_sleep = atof(ms);
    snprintf(g_tmp, sizeof g_tmp, "%s", envor("TMPDIR", "/tmp"));
    if (load_config(config) != 0) return 2;
    if (check) return describe();
    const char *outcome = run_boot_switch(watch);
    printf("%s\n", outcome);
    return strcmp(outcome, "error") == 0 ? 1 : 0;
}
