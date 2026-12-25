/* CARD-2623 witness helper for holder-probe-race.sh. Modes:
 *   churn                  four workers create and join 16 short threads in a loop while the
 *                          parent forks short-lived children; SIGTERM stops and reaps them all.
 *   nondumpable <ready>    a live process whose proc links are unreadable without CAP_SYS_PTRACE.
 *   cwd <dir>              a live process holding <dir> as its cwd. */
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <pthread.h>
#include <signal.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <sys/prctl.h>
#include <sys/wait.h>
#include <unistd.h>

#define WORKERS 4
#define THREADS 16

static volatile sig_atomic_t stopping;

static void stop(int signal_number) { (void)signal_number; stopping = 1; }

static void *brief(void *argument)
{
    usleep((useconds_t)(uintptr_t)argument);
    return NULL;
}

static void work(void)
{
    unsigned seed = (unsigned)getpid();
    for (;;) {
        pthread_t threads[THREADS];
        int started = 0;
        for (int i = 0; i < THREADS; i++)
            if (pthread_create(&threads[started], NULL, brief, (void *)(uintptr_t)(rand_r(&seed) % 201)) == 0)
                started++;
        for (int i = 0; i < started; i++) pthread_join(threads[i], NULL);
    }
}

static int churn(void)
{
    struct sigaction action;
    memset(&action, 0, sizeof(action));
    action.sa_handler = stop;
    sigaction(SIGTERM, &action, NULL);
    pid_t workers[WORKERS];
    pid_t parent = getpid();
    for (int i = 0; i < WORKERS; i++) {
        workers[i] = fork();
        if (workers[i] == 0) {
            prctl(PR_SET_PDEATHSIG, SIGKILL);
            if (getppid() != parent) _exit(0);
            signal(SIGTERM, SIG_DFL);
            work();
        }
        if (workers[i] < 0) return 1;
    }
    while (!stopping) {
        pid_t child = fork();
        if (child == 0) {
            usleep(100);
            _exit(0);
        }
        if (child > 0)
            while (waitpid(child, NULL, 0) < 0 && !stopping) {}
        usleep(100);
    }
    for (int i = 0; i < WORKERS; i++) kill(workers[i], SIGKILL);
    while (wait(NULL) > 0 || errno == EINTR) {}
    return 0;
}

int main(int argc, char **argv)
{
    if (argc == 2 && strcmp(argv[1], "churn") == 0) return churn();
    if (argc == 3 && strcmp(argv[1], "nondumpable") == 0) {
        if (prctl(PR_SET_DUMPABLE, 0, 0, 0, 0) != 0 || chdir("/") != 0) return 1;
        int ready = open(argv[2], O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0600);
        if (ready < 0) return 1;
        close(ready);
        pause();
        return 0;
    }
    if (argc == 3 && strcmp(argv[1], "cwd") == 0) {
        if (chdir(argv[2]) != 0) return 1;
        pause();
        return 0;
    }
    return 2;
}
