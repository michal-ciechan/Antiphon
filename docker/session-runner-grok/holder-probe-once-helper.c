/* CARD-2695 witness helper. Modes:
 *   shared <dir> <ready>   non-leader threads share one descriptor table; one thread holds a file under <dir>.
 *   private <dir> <ready>  shared siblings plus one thread that unshares its table and holds a file under <dir>.
 * The ready file is written only after this process has checked kcmp on its own threads.
 * Every thread allows an unrelated observer to compare tables (yama scope 1). */
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <pthread.h>
#include <sched.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/prctl.h>
#include <sys/syscall.h>
#include <unistd.h>

#ifndef PR_SET_PTRACER
#define PR_SET_PTRACER 0x59616d61
#endif
#ifndef PR_SET_PTRACER_ANY
#define PR_SET_PTRACER_ANY ((unsigned long)-1)
#endif

#define SHARED_WAITERS 16
#define PRIVATE_WAITERS 7

static int held = -1;
static int started;
static int sibling_tid = -1;
static int opener_tid = -1;
static pthread_mutex_t gate = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t ready_thread = PTHREAD_COND_INITIALIZER;

static void allow_compare(void)
{
    if (prctl(PR_SET_PTRACER, PR_SET_PTRACER_ANY) < 0)
        _exit(2);
}

static int same_files(int a, int b)
{
    long compared = syscall(SYS_kcmp, a, b, 2 /* KCMP_FILES */, 0, 0);
    if (compared < 0) return -1;
    return compared == 0 ? 0 : 1;
}

static void mark(int tid, int opener)
{
    pthread_mutex_lock(&gate);
    if (opener) opener_tid = tid;
    else if (sibling_tid < 0) sibling_tid = tid;
    started++;
    pthread_cond_signal(&ready_thread);
    pthread_mutex_unlock(&gate);
}

static void *linger(void *ignored)
{
    (void)ignored;
    allow_compare();
    mark((int)syscall(SYS_gettid), 0);
    pause();
    return NULL;
}

static void *open_shared(void *path)
{
    allow_compare();
    held = open(path, O_RDWR | O_CREAT | O_CLOEXEC, 0600);
    mark((int)syscall(SYS_gettid), 1);
    return NULL;
}

static char private_stack[65536];

/* pthread_create shares the descriptor table. unshare(CLONE_FILES) is refused in this
 * kernel, so the private holder is a thread cloned without CLONE_FILES. */
static int open_private(void *path)
{
    allow_compare();
    held = open(path, O_RDWR | O_CREAT | O_CLOEXEC, 0600);
    mark((int)syscall(SYS_gettid), 1);
    pause();
    return 0;
}

static int spawn(int count, void *(*fn)(void *), void *arg)
{
    for (int i = 0; i < count; i++) {
        pthread_t thread;
        if (pthread_create(&thread, NULL, fn, arg) != 0) return -1;
    }
    return 0;
}

static int wait_for(int count)
{
    pthread_mutex_lock(&gate);
    while (started < count) pthread_cond_wait(&ready_thread, &gate);
    pthread_mutex_unlock(&gate);
    return started;
}

static int write_ready(const char *path, const char *text)
{
    int fd = open(path, O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0644);
    if (fd < 0) return -1;
    size_t length = strlen(text);
    ssize_t wrote = write(fd, text, length);
    int error = close(fd);
    return wrote == (ssize_t)length && error == 0 ? 0 : -1;
}

int main(int argc, char **argv)
{
    if (argc != 4) return 2;
    int private_table = strcmp(argv[1], "private") == 0;
    if (!private_table && strcmp(argv[1], "shared") != 0) return 2;
    char file[4096];
    int length = snprintf(file, sizeof file, "%s/held", argv[2]);
    if (length < 0 || (size_t)length >= sizeof file) return 2;
    allow_compare();
    int waiters = private_table ? PRIVATE_WAITERS : SHARED_WAITERS;
    if (spawn(waiters, linger, NULL) != 0) return 2;
    if (private_table) {
        long created = clone(open_private, private_stack + sizeof private_stack,
            CLONE_VM | CLONE_SIGHAND | CLONE_THREAD | CLONE_FS, file);
        if (created < 0) {
            fprintf(stderr, "clone errno=%d\n", errno);
            return 2;
        }
    } else if (spawn(1, open_shared, file) != 0) {
        return 2;
    }
    if (wait_for(waiters + 1) != waiters + 1 || held < 0 || sibling_tid < 0 || opener_tid < 0) {
        fprintf(stderr, "setup started=%d held=%d sibling=%d opener=%d\n",
            started, held, sibling_tid, opener_tid);
        return 2;
    }
    int shared = same_files((int)getpid(), sibling_tid);
    int own = same_files((int)getpid(), opener_tid);
    int opener_ok = private_table ? own == 1 : (own == 0 || own == -1);
    if (shared != 0 || !opener_ok) {
        fprintf(stderr, "self-kcmp shared=%d opener=%d errno=%d\n", shared, own, errno);
        return 4;
    }
    char text[128];
    int live = waiters + 1 /* leader */ + (private_table ? 1 : 0);
    snprintf(text, sizeof text, "mode=%s threads=%d kcmp_shared=%d kcmp_private=%d\n",
        argv[1], live, shared, own);
    if (write_ready(argv[3], text) != 0) return 2;
    pause();
    return 0;
}
