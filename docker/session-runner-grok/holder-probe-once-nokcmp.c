/* CARD-2695 H-3: the probe's kcmp fails with EPERM. Other syscall numbers pass through. */
#define _GNU_SOURCE
#include <dlfcn.h>
#include <errno.h>
#include <stdarg.h>
#include <sys/syscall.h>
#include <unistd.h>

typedef long (*syscall_fn)(long, long, long, long, long, long, long);

static syscall_fn real;
static int looking;

long syscall(long number, ...)
{
    va_list ap;
    long a, b, c, d, e, f;
    va_start(ap, number);
    a = va_arg(ap, long);
    b = va_arg(ap, long);
    c = va_arg(ap, long);
    d = va_arg(ap, long);
    e = va_arg(ap, long);
    f = va_arg(ap, long);
    va_end(ap);
    if (number == SYS_kcmp && !looking) {
        errno = EPERM;
        return -1;
    }
    if (!real) {
        looking = 1;
        real = (syscall_fn)dlsym(RTLD_NEXT, "syscall");
        looking = 0;
    }
    return real(number, a, b, c, d, e, f);
}
