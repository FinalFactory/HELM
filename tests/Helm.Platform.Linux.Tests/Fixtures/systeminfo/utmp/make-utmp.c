/* Writes the utmp fixtures with glibc's own pututline, so the parser is tested against real records.
   Run by capture.sh in a gcc container once per architecture (amd64, arm64). */
#include <stdio.h>
#include <string.h>
#include <utmp.h>

static void put(short type, int pid, const char *line, const char *id, const char *user, const char *host,
                long sec, long usec)
{
    struct utmp u;
    memset(&u, 0, sizeof u);
    u.ut_type = type;
    u.ut_pid = pid;
    memcpy(u.ut_line, line, strnlen(line, sizeof u.ut_line));
    memcpy(u.ut_id, id, strnlen(id, sizeof u.ut_id));
    memcpy(u.ut_user, user, strnlen(user, sizeof u.ut_user));
    memcpy(u.ut_host, host, strnlen(host, sizeof u.ut_host));
    u.ut_tv.tv_sec = sec;
    u.ut_tv.tv_usec = usec;
    if (pututline(&u) == NULL) { perror("pututline"); }
}

int main(int argc, char **argv)
{
    FILE *f = fopen(argv[1], "w");
    if (f == NULL) { perror("fopen"); return 1; }
    fclose(f);
    if (utmpname(argv[1]) != 0) { perror("utmpname"); return 1; }
    setutent();
    put(BOOT_TIME, 0, "~", "~~", "reboot", "6.8.0-generic", 1760000000, 0);
    put(LOGIN_PROCESS, 900, "tty2", "tty2", "LOGIN", "", 1760000010, 0);
    put(USER_PROCESS, 1001, "tty1", "tty1", "alice", "", 1760000100, 250000);
    put(USER_PROCESS, 1002, "pts/3", "ts/3", "bob", "192.168.1.20", 1760003600, 999999);
    /* exactly 32 bytes: fills ut_user without a terminating NUL */
    put(USER_PROCESS, 1003, "pts/4", "ts/4", "carol-with-a-very-long-name-1234", "workstation.example.org", 1760007200, 0);
    put(USER_PROCESS, 1004, ":0", ":0", "dave", ":0", 1760010000, 0);
    put(DEAD_PROCESS, 1005, "pts/5", "ts/5", "", "", 1760011000, 0);
    /* its process is gone in the fixture's proc tree: a stale record, skipped like who(1) does */
    put(USER_PROCESS, 1006, "pts/6", "ts/6", "erin", "10.0.0.6", 1760012000, 0);
    endutent();
    printf("sizeof(struct utmp)=%zu\n", sizeof(struct utmp));
    return 0;
}
