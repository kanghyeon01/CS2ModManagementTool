#include "toml.h"

#include <ctype.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "util.h"

typedef struct {
    const char *s;
    size_t i;
    int line;
    char *err;
    int errlen;
    int failed;
} P;

static void fail(P *p, const char *msg) {
    if (!p->failed) snprintf(p->err, (size_t)p->errlen, "line %d: %s", p->line, msg);
    p->failed = 1;
}

static char cur(P *p) { return p->s[p->i]; }

static void skip_ws(P *p) {
    while (cur(p) == ' ' || cur(p) == '\t') p->i++;
}

/* whitespace, comments and newlines (inside arrays and between statements) */
static void skip_all(P *p) {
    for (;;) {
        char c = cur(p);
        if (c == ' ' || c == '\t' || c == '\r') p->i++;
        else if (c == '\n') { p->line++; p->i++; }
        else if (c == '#') { while (cur(p) && cur(p) != '\n') p->i++; }
        else break;
    }
}

static char *dupn(const char *s, size_t n) {
    char *o = (char *)malloc(n + 1);
    if (!o) return NULL;
    memcpy(o, s, n);
    o[n] = '\0';
    return o;
}

static void put_utf8(sbuf *sb, unsigned long cp) {
    char b[4];
    if (cp < 0x80) { b[0] = (char)cp; sb_append_n(sb, b, 1); }
    else if (cp < 0x800) { b[0] = (char)(0xC0 | (cp >> 6)); b[1] = (char)(0x80 | (cp & 0x3F)); sb_append_n(sb, b, 2); }
    else if (cp < 0x10000) { b[0] = (char)(0xE0 | (cp >> 12)); b[1] = (char)(0x80 | ((cp >> 6) & 0x3F)); b[2] = (char)(0x80 | (cp & 0x3F)); sb_append_n(sb, b, 3); }
    else { b[0] = (char)(0xF0 | (cp >> 18)); b[1] = (char)(0x80 | ((cp >> 12) & 0x3F)); b[2] = (char)(0x80 | ((cp >> 6) & 0x3F)); b[3] = (char)(0x80 | (cp & 0x3F)); sb_append_n(sb, b, 4); }
}

static char *parse_string(P *p) {
    sbuf sb;
    sb_init(&sb);
    char q = cur(p);
    int multi = p->s[p->i + 1] == q && p->s[p->i + 2] == q;
    p->i += multi ? 3 : 1;
    if (multi && cur(p) == '\n') { p->line++; p->i++; }
    for (;;) {
        char c = cur(p);
        if (!c) { fail(p, "unterminated string"); break; }
        if (multi && c == q && p->s[p->i + 1] == q && p->s[p->i + 2] == q) { p->i += 3; break; }
        if (!multi && c == q) { p->i++; break; }
        if (!multi && c == '\n') { fail(p, "newline in string"); break; }
        if (c == '\n') p->line++;
        if (q == '"' && c == '\\') {
            char e = p->s[p->i + 1];
            p->i += 2;
            switch (e) {
            case 'n': sb_append(&sb, "\n"); break;
            case 't': sb_append(&sb, "\t"); break;
            case 'r': sb_append(&sb, "\r"); break;
            case 'b': sb_append(&sb, "\b"); break;
            case 'f': sb_append(&sb, "\f"); break;
            case '"': sb_append(&sb, "\""); break;
            case '\\': sb_append(&sb, "\\"); break;
            case 'u':
            case 'U': {
                int len = e == 'u' ? 4 : 8;
                unsigned long cp = 0;
                for (int k = 0; k < len; k++) {
                    char h = cur(p);
                    if (!isxdigit((unsigned char)h)) { fail(p, "bad \\u escape"); break; }
                    cp = cp * 16 + (unsigned long)(isdigit((unsigned char)h) ? h - '0' : (tolower((unsigned char)h) - 'a' + 10));
                    p->i++;
                }
                put_utf8(&sb, cp);
                break;
            }
            case '\n':
                if (multi) { /* line-ending backslash */
                    p->line++;
                    while (cur(p) == ' ' || cur(p) == '\t' || cur(p) == '\n' || cur(p) == '\r') { if (cur(p) == '\n') p->line++; p->i++; }
                    break;
                }
                /* fallthrough */
            default: fail(p, "bad escape"); break;
            }
            continue;
        }
        sb_append_n(&sb, &p->s[p->i], 1);
        p->i++;
    }
    return sb_take(&sb);
}

static char *parse_key_part(P *p) {
    if (cur(p) == '"' || cur(p) == '\'') return parse_string(p);
    size_t st = p->i;
    while (isalnum((unsigned char)cur(p)) || cur(p) == '_' || cur(p) == '-') p->i++;
    if (p->i == st) { fail(p, "expected a key"); return dupn("", 0); }
    return dupn(p->s + st, p->i - st);
}

/* dotted key -> "a.b.c" */
static char *parse_key(P *p) {
    sbuf sb;
    sb_init(&sb);
    for (;;) {
        skip_ws(p);
        char *part = parse_key_part(p);
        sb_append(&sb, part);
        free(part);
        skip_ws(p);
        if (cur(p) != '.') break;
        p->i++;
        sb_append(&sb, ".");
    }
    return sb_take(&sb);
}

static void add(tconf *c, const char *key, char *value, int n, char **items) {
    if (c->n == c->cap) {
        int cap = c->cap ? c->cap * 2 : 64;
        tentry *ne = (tentry *)realloc(c->e, sizeof(tentry) * (size_t)cap);
        if (!ne) return;
        c->e = ne;
        c->cap = cap;
    }
    tentry *t = &c->e[c->n++];
    t->key = dupn(key, strlen(key));
    t->value = value;
    t->n = n;
    t->items = items;
}

static char *parse_scalar(P *p) {
    if (cur(p) == '"' || cur(p) == '\'') return parse_string(p);
    size_t st = p->i;
    while (cur(p) && cur(p) != ',' && cur(p) != ']' && cur(p) != '}' && cur(p) != '\n' && cur(p) != '#' && cur(p) != '\r') p->i++;
    size_t en = p->i;
    while (en > st && (p->s[en - 1] == ' ' || p->s[en - 1] == '\t')) en--;
    if (en == st) fail(p, "expected a value");
    return dupn(p->s + st, en - st);
}

static void parse_value(P *p, tconf *c, const char *key);

static void parse_inline_table(P *p, tconf *c, const char *prefix) {
    p->i++; /* { */
    for (;;) {
        skip_all(p);
        if (cur(p) == '}') { p->i++; return; }
        if (!cur(p) || p->failed) { fail(p, "unterminated inline table"); return; }
        char *k = parse_key(p);
        skip_ws(p);
        if (cur(p) != '=') { fail(p, "expected '='"); free(k); return; }
        p->i++;
        skip_ws(p);
        sbuf full;
        sb_init(&full);
        sb_appendf(&full, "%s.%s", prefix, k);
        parse_value(p, c, sb_str(&full));
        sb_free(&full);
        free(k);
        skip_all(p);
        if (cur(p) == ',') p->i++;
    }
}

static void parse_value(P *p, tconf *c, const char *key) {
    if (cur(p) == '{') {
        parse_inline_table(p, c, key);
        return;
    }
    if (cur(p) == '[') {
        p->i++;
        int n = 0, cap = 8;
        char **items = (char **)malloc(sizeof(char *) * (size_t)cap);
        int idx = 0;
        for (;;) {
            skip_all(p);
            if (cur(p) == ']') { p->i++; break; }
            if (!cur(p) || p->failed) { fail(p, "unterminated array"); break; }
            if (cur(p) == '{') { /* array of inline tables: key.N.field */
                sbuf sub;
                sb_init(&sub);
                sb_appendf(&sub, "%s.%d", key, idx);
                parse_inline_table(p, c, sb_str(&sub));
                sb_free(&sub);
            } else if (cur(p) == '[') { /* nested arrays are not used by the agent: skip */
                int depth = 0;
                do {
                    if (cur(p) == '[') depth++;
                    else if (cur(p) == ']') depth--;
                    else if (cur(p) == '\n') p->line++;
                    p->i++;
                } while (cur(p) && depth > 0);
            } else {
                if (n == cap) {
                    cap *= 2;
                    items = (char **)realloc(items, sizeof(char *) * (size_t)cap);
                }
                items[n++] = parse_scalar(p);
            }
            idx++;
            skip_all(p);
            if (cur(p) == ',') p->i++;
        }
        add(c, key, NULL, n, items);
        return;
    }
    add(c, key, parse_scalar(p), 0, NULL);
}

typedef struct {
    char *name;
    int count;
} tarr;

int toml_parse(tconf *c, const char *text, char *err, int errlen) {
    P p = {text, 0, 1, err, errlen, 0};
    if ((unsigned char)text[0] == 0xEF && (unsigned char)text[1] == 0xBB && (unsigned char)text[2] == 0xBF) p.i = 3;
    char prefix[512] = "";
    tarr arrs[32];
    int narr = 0;
    while (!p.failed) {
        skip_all(&p);
        if (!cur(&p)) break;
        if (cur(&p) == '[') {
            int dbl = p.s[p.i + 1] == '[';
            p.i += dbl ? 2 : 1;
            char *name = parse_key(&p);
            skip_ws(&p);
            if (cur(&p) != ']' || (dbl && p.s[p.i + 1] != ']')) { fail(&p, "bad table header"); free(name); break; }
            p.i += dbl ? 2 : 1;
            if (dbl) {
                int k;
                for (k = 0; k < narr; k++)
                    if (strcmp(arrs[k].name, name) == 0) break;
                if (k == narr && narr < 32) { arrs[narr].name = dupn(name, strlen(name)); arrs[narr].count = 0; narr++; }
                int idx = k < narr ? arrs[k].count++ : 0;
                snprintf(prefix, sizeof prefix, "%s.%d.", name, idx);
                char cnt[600];
                snprintf(cnt, sizeof cnt, "%s.#", name);
                char num[16];
                snprintf(num, sizeof num, "%d", idx + 1);
                add(c, cnt, dupn(num, strlen(num)), 0, NULL);
            } else {
                snprintf(prefix, sizeof prefix, "%s.", name);
            }
            free(name);
            continue;
        }
        char *k = parse_key(&p);
        skip_ws(&p);
        if (cur(&p) != '=') { fail(&p, "expected '='"); free(k); break; }
        p.i++;
        skip_ws(&p);
        char full[1024];
        snprintf(full, sizeof full, "%s%s", prefix, k);
        free(k);
        parse_value(&p, c, full);
        skip_ws(&p);
        if (cur(&p) == '#') while (cur(&p) && cur(&p) != '\n') p.i++;
        if (cur(&p) == '\r') p.i++;
        if (cur(&p) && cur(&p) != '\n') fail(&p, "text after a value");
    }
    for (int k = 0; k < narr; k++) free(arrs[k].name);
    return p.failed ? -1 : 0;
}

const tentry *toml_find(const tconf *c, const char *key) {
    for (int i = c->n - 1; i >= 0; i--)
        if (strcmp(c->e[i].key, key) == 0) return &c->e[i];
    return NULL;
}

const char *toml_str(const tconf *c, const char *key, const char *def) {
    const tentry *t = toml_find(c, key);
    return t && t->value ? t->value : def;
}

double toml_num(const tconf *c, const char *key, double def) {
    const char *v = toml_str(c, key, NULL);
    if (!v) return def;
    char buf[64];
    size_t j = 0;
    for (const char *s = v; *s && j + 1 < sizeof buf; s++)
        if (*s != '_') buf[j++] = *s;
    buf[j] = '\0';
    char *end;
    double d = strtod(buf, &end);
    return end == buf ? def : d;
}

int toml_bool(const tconf *c, const char *key, int def) {
    const char *v = toml_str(c, key, NULL);
    if (!v) return def;
    if (strcmp(v, "true") == 0) return 1;
    if (strcmp(v, "false") == 0) return 0;
    return def;
}

int toml_count(const tconf *c, const char *table_array) {
    char k[600];
    snprintf(k, sizeof k, "%s.#", table_array);
    return (int)toml_num(c, k, 0);
}

void toml_free(tconf *c) {
    for (int i = 0; i < c->n; i++) {
        free(c->e[i].key);
        free(c->e[i].value);
        for (int j = 0; j < c->e[i].n; j++) free(c->e[i].items[j]);
        free(c->e[i].items);
    }
    free(c->e);
    c->e = NULL;
    c->n = c->cap = 0;
}
