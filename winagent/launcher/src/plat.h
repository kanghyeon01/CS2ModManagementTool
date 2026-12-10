/* Platform layer of the resident agent: Windows for real use, POSIX for the tests. Paths and
 * strings are UTF-8 everywhere; the Windows side converts to UTF-16 at the API boundary. */
#ifndef CS2MMT_PLAT_H
#define CS2MMT_PLAT_H

#include <stdio.h>

/* Runs argv without a shell and without a window. Standard output and error go to out_path
 * (NULL: discarded), stdin_data (may be NULL) is fed through a temporary file in tmp_dir.
 * timeout_s <= 0 waits forever. Returns the exit code, 124 on timeout, -1 when it could not
 * start. A timed-out program is stopped together with its children. */
int plat_run(char *const argv[], const char *stdin_data, const char *out_path, int timeout_s, const char *tmp_dir);
/* Starts argv detached (no window, not waited for). 0 on success. */
int plat_spawn_detached(char *const argv[]);

void plat_sleep(double seconds);
double plat_now(void);        /* Unix time, seconds */
double plat_boot_time(void);  /* Unix time of the last boot */
double plat_idle_seconds(void); /* since the last keyboard/mouse input; 0 when unknown */
int plat_process_running(const char *image); /* e.g. "Cities2.exe" */

FILE *plat_fopen(const char *path, const char *mode);
int plat_exists(const char *path);
int plat_is_dir(const char *path);
int plat_mkdirs(const char *path);
int plat_remove(const char *path);
int plat_rename(const char *from, const char *to); /* replaces an existing file */
int plat_rmtree(const char *path);
char *plat_getenv(const char *name); /* malloc'd UTF-8 or NULL */
void plat_setenv(const char *name, const char *value);
char *plat_self_path(void);           /* malloc'd */
char *plat_abspath(const char *path); /* malloc'd */
int plat_single_instance(const char *lock_path); /* 0: we are the only one */
void plat_release_instance(void);
void plat_get_args(int *argc, char ***argv); /* UTF-8 command line */

#ifdef _WIN32
#define PATH_SEP '\\'
#define EXE_SUFFIX ".exe"
#else
#define PATH_SEP '/'
#define EXE_SUFFIX ""
#endif

#endif
