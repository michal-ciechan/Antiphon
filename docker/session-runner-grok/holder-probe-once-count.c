/* CARD-2695: counts openat of a watched process's "fd" directories. */
#define _GNU_SOURCE
#include <dlfcn.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

static int (*real_openat)(int, const char *, int);
static int (*real_openat2)(int, const char *, int);
static int watch;
static int hits;

static void note(int dirfd, const char *path)
{
    if (watch <= 0 || !path || strcmp(path, "fd") != 0) return;
    char link[64];
    char target[256];
    snprintf(link, sizeof link, "/proc/self/fd/%d", dirfd);
    ssize_t n = readlink(link, target, sizeof target - 1);
    if (n < 0) return;
    target[n] = 0;
    char prefix[64];
    int prefix_length = snprintf(prefix, sizeof prefix, "/proc/%d/task/", watch);
    if (prefix_length > 0 && strncmp(target, prefix, (size_t)prefix_length) == 0) hits++;
}

/* glibc declares openat variadic. The probe calls it with three arguments. */
int openat(int fd, const char *path, int flags, ...)
{
    if (!real_openat) real_openat = (int (*)(int, const char *, int))dlsym(RTLD_NEXT, "openat");
    int opened = real_openat(fd, path, flags);
    if (opened >= 0) note(fd, path);
    return opened;
}

int __openat_2(int fd, const char *path, int flags)
{
    if (!real_openat2) real_openat2 = (int (*)(int, const char *, int))dlsym(RTLD_NEXT, "__openat_2");
    int opened = real_openat2(fd, path, flags);
    if (opened >= 0) note(fd, path);
    return opened;
}

static void dump(void)
{
    const char *out = getenv("HOLDER_COUNT");
    if (!out) return;
    FILE *file = fopen(out, "w");
    if (!file) return;
    fprintf(file, "%d\n", hits);
    fclose(file);
}

__attribute__((constructor)) static void init(void)
{
    const char *watched = getenv("HOLDER_WATCH");
    if (watched) watch = atoi(watched);
    atexit(dump);
}
