#define _GNU_SOURCE
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/prctl.h>
#include <sys/statfs.h>
#include <unistd.h>

#define PROC_SUPER_MAGIC 0x9fa0
#define PF_KTHREAD 0x00200000

/* A read-only observer. Its only result is a PID and holder kind, never a proc link or command line. */
static int positive_number(const char *value)
{
    char *end;
    if (*value < '1' || *value > '9') return 0;
    errno = 0;
    long number = strtol(value, &end, 10);
    return errno == 0 && *end == 0 && number <= INT_MAX ? (int)number : 0;
}

static bool gone(int error) { return error == ENOENT || error == ESRCH; }

static DIR *open_dir(int parent, const char *name)
{
    int fd = openat(parent, name, O_RDONLY | O_CLOEXEC | O_DIRECTORY | O_NOFOLLOW);
    if (fd < 0) return NULL;
    DIR *directory = fdopendir(fd);
    if (!directory) {
        int error = errno;
        close(fd);
        errno = error;
    }
    return directory;
}

static bool cannot_hold(int task)
{
    char stat[1024];
    int fd = openat(task, "stat", O_RDONLY | O_CLOEXEC | O_NOFOLLOW);
    if (fd < 0) return gone(errno);
    ssize_t size = read(fd, stat, sizeof(stat) - 1);
    int error = errno;
    close(fd);
    if (size < 0) return gone(error);
    if (size == 0) return false;
    stat[size] = 0;
    char *end = strrchr(stat, ')');
    char state;
    unsigned flags;
    if (!end || sscanf(end + 1, " %c %*d %*d %*d %*d %*d %u", &state, &flags) != 2)
        return false;
    return state == 'Z' || state == 'X' || state == 'x' || (flags & PF_KTHREAD) != 0;
}

static bool beneath(const char *value, size_t length, const char *path, size_t path_length)
{
    return length >= path_length && memcmp(value, path, path_length) == 0
        && (length == path_length || value[path_length] == '/');
}

/* Return 1 for a match, 0 for another object, or -1 with errno if the link was unobservable. */
static int observe(int directory, const char *name, const char *path, size_t length)
{
    char link[PATH_MAX + sizeof(" (deleted)")];
    ssize_t read_size = readlinkat(directory, name, link, sizeof(link));
    if (read_size < 0) return -1;
    size_t size = (size_t)read_size;
    if (size == sizeof(link)) {
        errno = ENAMETOOLONG;
        return -1;
    }
    if (beneath(link, size, path, length)) return 1;
    size_t suffix = sizeof(" (deleted)") - 1;
    return size >= suffix && memcmp(link + size - suffix, " (deleted)", suffix) == 0
        && beneath(link, size - suffix, path, length);
}

static void scan_thread(int task, const char *path, size_t length, bool ignore_fds, bool *complete, char *holder)
{
    if (cannot_hold(task)) return;
    int cwd = observe(task, "cwd", path, length);
    if (cwd < 0 && !cannot_hold(task)) *complete = false;
    if (cwd == 1) *holder = 'c';
    if (ignore_fds) return;
    DIR *entries = open_dir(task, "fd");
    if (!entries) {
        if (!cannot_hold(task)) *complete = false;
        return;
    }
    for (;;) {
        errno = 0;
        struct dirent *entry = readdir(entries);
        if (!entry) {
            if (errno) *complete = false;
            break;
        }
        if (entry->d_name[0] == '.') continue;
        int result = observe(dirfd(entries), entry->d_name, path, length);
        if (result < 0 && !gone(errno)) *complete = false;
        if (result == 1 && !*holder) *holder = 'f';
    }
    closedir(entries);
}

static bool scan_process(int process, const char *path, size_t length, int pid, bool ignore_fds, bool *complete)
{
    DIR *threads = open_dir(process, "task");
    if (!threads) {
        if (!gone(errno)) *complete = false;
        return true;
    }
    char holder = 0;
    for (;;) {
        errno = 0;
        struct dirent *entry = readdir(threads);
        if (!entry) {
            if (errno) *complete = false;
            break;
        }
        if (!positive_number(entry->d_name)) continue;
        int task = openat(dirfd(threads), entry->d_name, O_PATH | O_CLOEXEC | O_DIRECTORY | O_NOFOLLOW);
        if (task < 0) {
            if (!gone(errno)) *complete = false;
            continue;
        }
        scan_thread(task, path, length, ignore_fds, complete, &holder);
        close(task);
    }
    closedir(threads);
    return !holder || printf("%d %c\n", pid, holder) > 0;
}

int main(int argc, char **argv)
{
    if (argc != 4 || argv[1][0] != '/' || argv[1][1] == 0
        || (strcmp(argv[3], "0") != 0 && strcmp(argv[3], "1") != 0))
        return 2;
    int observer = positive_number(argv[2]);
    size_t length = strlen(argv[1]);
    if (!observer || length >= PATH_MAX) return 2;
    if (prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) < 0) return 2;
    alarm(4);
    DIR *proc = open_dir(AT_FDCWD, "/proc");
    if (!proc) return 2;
    struct statfs fs;
    if (fstatfs(dirfd(proc), &fs) != 0 || fs.f_type != PROC_SUPER_MAGIC) {
        closedir(proc);
        return 2;
    }
    bool complete = true;
    bool saw_observer = false;
    for (;;) {
        errno = 0;
        struct dirent *entry = readdir(proc);
        if (!entry) {
            if (errno) complete = false;
            break;
        }
        int pid = positive_number(entry->d_name);
        if (!pid) continue;
        int process = openat(dirfd(proc), entry->d_name, O_PATH | O_CLOEXEC | O_DIRECTORY | O_NOFOLLOW);
        if (process < 0) {
            if (!gone(errno)) complete = false;
            continue;
        }
        if (pid == observer) saw_observer = true;
        bool printed = scan_process(process, argv[1], length, pid, pid == observer && argv[3][0] == '1', &complete);
        close(process);
        if (!printed) { complete = false; break; }
    }
    closedir(proc);
    return complete && saw_observer && fflush(stdout) == 0 ? 0 : 1;
}
