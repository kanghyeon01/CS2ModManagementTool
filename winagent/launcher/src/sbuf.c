/* The growable string of sentinel/src/util.h (the rest of util.c is POSIX-only). */
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "util.h"

void sb_init(sbuf *sb) {
    sb->buf = NULL;
    sb->len = 0;
    sb->cap = 0;
    sb->oom = 0;
}

void sb_free(sbuf *sb) {
    free(sb->buf);
    sb_init(sb);
}

static int sb_reserve(sbuf *sb, size_t extra) {
    if (sb->oom) return -1;
    if (sb->len + extra + 1 <= sb->cap) return 0;
    size_t cap = sb->cap ? sb->cap : 256;
    while (cap < sb->len + extra + 1) {
        if (cap > ((size_t)1 << 30)) {
            sb->oom = 1;
            return -1;
        }
        cap *= 2;
    }
    char *nb = (char *)realloc(sb->buf, cap);
    if (!nb) {
        sb->oom = 1;
        return -1;
    }
    sb->buf = nb;
    sb->cap = cap;
    return 0;
}

void sb_append_n(sbuf *sb, const char *s, size_t n) {
    if (sb_reserve(sb, n) != 0) return;
    memcpy(sb->buf + sb->len, s, n);
    sb->len += n;
    sb->buf[sb->len] = '\0';
}

void sb_append(sbuf *sb, const char *s) {
    if (s) sb_append_n(sb, s, strlen(s));
}

void sb_appendf(sbuf *sb, const char *fmt, ...) {
    va_list ap, ap2;
    va_start(ap, fmt);
    va_copy(ap2, ap);
    int need = vsnprintf(NULL, 0, fmt, ap);
    va_end(ap);
    if (need >= 0 && sb_reserve(sb, (size_t)need) == 0) {
        vsnprintf(sb->buf + sb->len, (size_t)need + 1, fmt, ap2);
        sb->len += (size_t)need;
    }
    va_end(ap2);
}

char *sb_take(sbuf *sb) {
    char *b = sb->buf ? sb->buf : (char *)calloc(1, 1);
    sb_init(sb);
    return b;
}

const char *sb_str(const sbuf *sb) {
    return sb->buf ? sb->buf : "";
}
