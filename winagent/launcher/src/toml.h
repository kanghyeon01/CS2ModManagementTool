/* A small TOML reader for agent.toml: tables, arrays of tables ("controllers.0.url"), inline
 * tables, strings, numbers, booleans and arrays of those. Values are kept as text. */
#ifndef CS2MMT_TOML_H
#define CS2MMT_TOML_H

typedef struct {
    char *key;    /* "agent.host_id", "controllers.1.url", "agent.worker_cmd" */
    char *value;  /* scalar text (NULL for an array) */
    int n;        /* array length */
    char **items; /* array items as text */
} tentry;

typedef struct {
    int n, cap;
    tentry *e;
} tconf;

/* Parses text and adds its keys (a later file overrides earlier keys). 0 on success. */
int toml_parse(tconf *c, const char *text, char *err, int errlen);
const tentry *toml_find(const tconf *c, const char *key);
const char *toml_str(const tconf *c, const char *key, const char *def);
double toml_num(const tconf *c, const char *key, double def);
int toml_bool(const tconf *c, const char *key, int def);
int toml_count(const tconf *c, const char *table_array); /* number of [[name]] tables */
void toml_free(tconf *c);

#endif
