#define _GNU_SOURCE
#include <errno.h>
#include <link.h>
#include <pthread.h>
#include <signal.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/prctl.h>
#include <sys/syscall.h>
#include <sys/types.h>
#include <sys/uio.h>
#include <time.h>
#include <ucontext.h>
#include <unistd.h>

#define PC_API __attribute__((visibility("default")))
#define PC_VERSION 1
#define PC_STACK 16384
#define PC_SLOTS 256
#define PC_THREADS 64
#define PC_FRAMES 64
#define PC_HASH 16384
#define PC_MODULES 32
#define PC_MAGIC 0x50435448u

#define PF_JOBEXEC 1
#define PF_WRAP 2
#define PF_DETAIL 4
#define PF_ROOT 8
#define PF_WAKE 16

#define REG_NONE 2

typedef struct {
    uint32_t magic;
    int32_t tid;
    int32_t group;
    int32_t armed;
    timer_t timer;
    int64_t last_ns;
} pc_thread;

typedef struct {
    atomic_int state;
    int32_t group;
    int32_t segment;
    int32_t bytes;
    int64_t weight;
    uint64_t rip;
    uint64_t rsp;
    uint64_t rbp;
    uint8_t stack[PC_STACK];
} pc_slot;

typedef struct {
    int32_t used;
    int32_t group;
    int32_t segment;
    int32_t job;
    int32_t stage;
    int32_t detail;
    int32_t leaf;
    int32_t pad;
    int64_t samples;
    int64_t ns;
} pc_entry;

typedef struct {
    int64_t signals;
    int64_t dropped;
    int64_t processed;
    int64_t unwound;
    int64_t guessed;
    int64_t broken;
    int64_t overflow;
    int64_t threads;
    int64_t signo;
    int64_t handler_ns;
    int64_t drain_ns;
} pc_stats;

typedef struct {
    uint64_t lo;
    uint64_t hi;
    int32_t id;
} pc_module;

typedef struct {
    const char *want;
    uint64_t base;
    uint64_t lo;
    uint64_t hi;
    char id[65];
    int found;
} pc_find;

typedef void (*pc_row_cb)(int32_t, int32_t, int32_t, int32_t, int32_t, int32_t, int64_t, int64_t);
typedef void (*pc_stack_cb)(int32_t, int32_t, int64_t, const int32_t *, int32_t);

static pc_thread threads[PC_THREADS];
static int nthreads;
static pc_slot *slots;
static atomic_uint ring;
static atomic_int running;
static atomic_int in_handler;
static int signo;
static int handler_set;
static volatile int32_t segment_cell = -1;
static pthread_t drainer;
static int drainer_on;
static pthread_mutex_t gate = PTHREAD_MUTEX_INITIALIZER;

static uint64_t mod_base, text_lo, text_hi;
static int32_t nfunc;
static const uint32_t *f_start;
static const uint32_t *f_size;
static const uint8_t *f_flags;
static int32_t ncfi;
static const uint32_t *c_pc;
static const uint32_t *c_info;

static pc_module modules[PC_MODULES];
static int nmodules;

static pc_entry *table;
static int table_used;

static atomic_llong st_signals, st_dropped, st_handler_ns;
static int64_t st_processed, st_unwound, st_guessed, st_broken, st_overflow, st_drain_ns;

static int32_t raw_keep;
static int32_t raw_n;
static struct {
    int32_t group;
    int32_t segment;
    int64_t ns;
    int32_t n;
    int32_t f[PC_FRAMES];
} raw[512];

static int64_t mono_ns(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (int64_t)ts.tv_sec * 1000000000LL + ts.tv_nsec;
}

static int64_t cpu_ns(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_THREAD_CPUTIME_ID, &ts);
    return (int64_t)ts.tv_sec * 1000000000LL + ts.tv_nsec;
}

static void on_signal(int sig, siginfo_t *si, void *ctx)
{
    (void)sig;
    if (si->si_code != SI_TIMER) {
        return;
    }
    int saved = errno;
    atomic_fetch_add(&in_handler, 1);
    pc_thread *t = (pc_thread *)si->si_value.sival_ptr;
    if (atomic_load(&running) && t >= threads && t < threads + PC_THREADS && t->magic == PC_MAGIC) {
        int64_t h0 = mono_ns();
        int64_t now = cpu_ns();
        int64_t w = now - t->last_ns;
        t->last_ns = now;
        atomic_fetch_add(&st_signals, 1);
        unsigned int i = atomic_fetch_add(&ring, 1) % PC_SLOTS;
        pc_slot *s = &slots[i];
        int expected = 0;
        if (w <= 0 || w > 1000000000LL || !atomic_compare_exchange_strong(&s->state, &expected, 1)) {
            atomic_fetch_add(&st_dropped, 1);
        } else {
            const ucontext_t *uc = (const ucontext_t *)ctx;
            s->group = t->group;
            s->segment = (t->group == 0) ? segment_cell : -1;
            s->weight = w;
            s->rip = (uint64_t)uc->uc_mcontext.gregs[REG_RIP];
            s->rsp = (uint64_t)uc->uc_mcontext.gregs[REG_RSP];
            s->rbp = (uint64_t)uc->uc_mcontext.gregs[REG_RBP];
            struct iovec l = { s->stack, PC_STACK };
            struct iovec r = { (void *)(uintptr_t)s->rsp, PC_STACK };
            ssize_t n = syscall(SYS_process_vm_readv, (long)getpid(), &l, 1UL, &r, 1UL, 0UL);
            s->bytes = (n > 0) ? (int32_t)n : 0;
            atomic_store(&s->state, 2);
        }
        atomic_fetch_add(&st_handler_ns, mono_ns() - h0);
    }
    atomic_fetch_sub(&in_handler, 1);
    errno = saved;
}

static int32_t func_of(uint64_t pc)
{
    uint32_t a = (uint32_t)(pc - mod_base);
    int32_t lo = 0, hi = nfunc - 1, best = -1;
    while (lo <= hi) {
        int32_t m = (lo + hi) / 2;
        if (f_start[m] <= a) {
            best = m;
            lo = m + 1;
        } else {
            hi = m - 1;
        }
    }
    if (best < 0 || a >= f_start[best] + f_size[best]) {
        return -1;
    }
    return best;
}

static uint32_t cfi_of(uint64_t pc)
{
    uint32_t a = (uint32_t)(pc - mod_base);
    int32_t lo = 0, hi = ncfi - 1, best = -1;
    while (lo <= hi) {
        int32_t m = (lo + hi) / 2;
        if (c_pc[m] <= a) {
            best = m;
            lo = m + 1;
        } else {
            hi = m - 1;
        }
    }
    return (best < 0) ? REG_NONE : c_info[best];
}

static int in_text(uint64_t pc)
{
    return pc >= text_lo && pc < text_hi;
}

static int after_call(uint64_t pc)
{
    if (pc < text_lo + 8) {
        return 0;
    }
    const uint8_t *p = (const uint8_t *)(uintptr_t)pc;
    if (p[-5] == 0xE8) {
        return 1;
    }
    for (int k = 2; k <= 7; k++) {
        if (p[-k] == 0xFF && ((p[-k + 1] >> 3) & 7) == 2) {
            return 1;
        }
    }
    return 0;
}

static int rd(const pc_slot *s, uint64_t addr, uint64_t *v)
{
    if (addr < s->rsp || (addr & 7) || addr + 8 > s->rsp + (uint64_t)s->bytes) {
        return 0;
    }
    memcpy(v, s->stack + (addr - s->rsp), 8);
    return 1;
}

static int32_t module_of(uint64_t pc)
{
    int n = nmodules;
    for (int i = 0; i < n; i++) {
        if (pc >= modules[i].lo && pc < modules[i].hi) {
            return -2 - modules[i].id;
        }
    }
    return -1;
}

static int unwind(const pc_slot *s, int32_t *out, int *exact)
{
    uint64_t pc = s->rip, sp = s->rsp, bp = s->rbp;
    int n = 0, leaf = 1, scans = 0;
    *exact = -1;
    while (n < PC_FRAMES) {
        if (!in_text(pc)) {
            if (leaf) {
                out[n++] = module_of(pc);
            }
            if (*exact < 0) {
                *exact = n;
            }
            if (++scans > 4) {
                break;
            }
            uint64_t a = sp, v = 0;
            int hit = 0;
            for (; rd(s, a, &v); a += 8) {
                if (in_text(v) && after_call(v)) {
                    hit = 1;
                    break;
                }
            }
            if (!hit) {
                break;
            }
            st_guessed++;
            pc = v;
            sp = a + 8;
            leaf = 0;
            continue;
        }
        int32_t f = func_of(leaf ? pc : pc - 1);
        out[n++] = f;
        uint32_t ci = cfi_of(leaf ? pc : pc - 1);
        uint32_t reg = ci & 3;
        if (reg == REG_NONE) {
            break;
        }
        uint64_t cfa = (reg == 0 ? sp : bp) + (uint64_t)((ci >> 2) & 0x7FFFF) * 8;
        uint64_t ra;
        if (cfa <= sp || !rd(s, cfa - 8, &ra)) {
            break;
        }
        uint32_t bo = (ci >> 21) * 8;
        if (bo) {
            uint64_t nb;
            if (rd(s, cfa - bo, &nb)) {
                bp = nb;
            }
        }
        sp = cfa;
        pc = ra;
        leaf = 0;
        if (pc < 4096) {
            break;
        }
    }
    if (*exact < 0) {
        *exact = n;
    }
    return n;
}

static void add(const pc_slot *s, int32_t job, int32_t stage, int32_t detail, int32_t leaf)
{
    uint32_t h = 2166136261u;
    int32_t k[6] = { s->group, s->segment, job, stage, detail, leaf };
    for (int i = 0; i < 6; i++) {
        h = (h ^ (uint32_t)k[i]) * 16777619u;
        h ^= h >> 13;
    }
    for (int p = 0; p < PC_HASH; p++) {
        pc_entry *e = &table[(h + (uint32_t)p) % PC_HASH];
        if (!e->used) {
            if (table_used >= PC_HASH * 3 / 4) {
                break;
            }
            table_used++;
            e->used = 1;
            e->group = k[0];
            e->segment = k[1];
            e->job = k[2];
            e->stage = k[3];
            e->detail = k[4];
            e->leaf = k[5];
            e->samples = 1;
            e->ns = s->weight;
            return;
        }
        if (e->group == k[0] && e->segment == k[1] && e->job == k[2] && e->stage == k[3] && e->detail == k[4] && e->leaf == k[5]) {
            e->samples++;
            e->ns += s->weight;
            return;
        }
    }
    st_overflow++;
}

static void process(const pc_slot *s)
{
    int32_t f[PC_FRAMES];
    int exact = 0;
    int n = unwind(s, f, &exact);
    st_processed++;
    if (n == 0) {
        st_broken++;
        return;
    }
    int32_t job = -1, stage = -1, detail = -1, wake = -1, pick = -1;
    int r = -1, kind = 0;
    for (int i = 0; i < n; i++) {
        if (f[i] < 0) {
            continue;
        }
        uint8_t fl = f_flags[f[i]];
        if (fl & (PF_JOBEXEC | PF_ROOT)) {
            r = i;
            kind = (fl & PF_JOBEXEC) ? 1 : 2;
            break;
        }
        if ((fl & PF_WAKE) && wake < 0) {
            wake = f[i];
        }
        if ((fl & PF_DETAIL) && pick < 0) {
            pick = f[i];
        }
    }
    if (kind) {
        st_unwound++;
        int physics = kind == 2;
        int j = r - 1;
        if (kind == 1) {
            job = (j >= 0) ? f[j] : f[r];
            if (j >= 0 && f[j] >= 0 && (f_flags[f[j]] & PF_WRAP)) {
                physics = 1;
            }
        }
        if (physics) {
            while (j >= 0 && f[j] >= 0 && (f_flags[f[j]] & PF_WRAP)) {
                j--;
            }
            if (j >= 0) {
                stage = f[j--];
            }
            while (j >= 0 && f[j] >= 0 && (f_flags[f[j]] & PF_WRAP)) {
                j--;
            }
            detail = (wake >= 0) ? wake : ((pick >= 0) ? pick : ((j >= 0) ? f[j] : -1));
        } else {
            detail = wake;
        }
    } else if (exact > 0) {
        stage = f[exact - 1];
        detail = wake;
    }
    add(s, job, stage, detail, -1);
    if (raw_keep > 0 && raw_n < 512 && raw_n < raw_keep) {
        raw[raw_n].group = s->group;
        raw[raw_n].segment = s->segment;
        raw[raw_n].ns = s->weight;
        raw[raw_n].n = n;
        memcpy(raw[raw_n].f, f, sizeof(int32_t) * (size_t)n);
        raw_n++;
    }
}

static void *drain_loop(void *arg)
{
    (void)arg;
    prctl(PR_SET_NAME, "ProfLogCpu", 0, 0, 0);
    while (atomic_load(&running)) {
        struct timespec ts = { 0, 50000000 };
        nanosleep(&ts, NULL);
        int64_t t0 = cpu_ns();
        pthread_mutex_lock(&gate);
        for (int i = 0; i < PC_SLOTS; i++) {
            if (atomic_load(&slots[i].state) == 2) {
                process(&slots[i]);
                atomic_store(&slots[i].state, 0);
            }
        }
        st_drain_ns += cpu_ns() - t0;
        pthread_mutex_unlock(&gate);
    }
    return NULL;
}

static int on_module(struct dl_phdr_info *info, size_t size, void *ud)
{
    (void)size;
    pc_find *f = (pc_find *)ud;
    if (!info->dlpi_name) {
        return 0;
    }
    const char *b = strrchr(info->dlpi_name, '/');
    b = b ? b + 1 : info->dlpi_name;
    if (strcmp(b, f->want) != 0) {
        return 0;
    }
    f->found = 1;
    f->base = info->dlpi_addr;
    for (int i = 0; i < info->dlpi_phnum; i++) {
        const ElfW(Phdr) *ph = &info->dlpi_phdr[i];
        if (ph->p_type == PT_LOAD && (ph->p_flags & PF_X)) {
            f->lo = info->dlpi_addr + ph->p_vaddr;
            f->hi = f->lo + ph->p_memsz;
        }
        if (ph->p_type == PT_NOTE) {
            const uint8_t *p = (const uint8_t *)(uintptr_t)(info->dlpi_addr + ph->p_vaddr);
            const uint8_t *e = p + ph->p_memsz;
            while (p + sizeof(ElfW(Nhdr)) <= e) {
                const ElfW(Nhdr) *nh = (const ElfW(Nhdr) *)p;
                const uint8_t *nm = p + sizeof(*nh);
                const uint8_t *ds = nm + ((nh->n_namesz + 3) & ~3u);
                if (nh->n_type == NT_GNU_BUILD_ID && nh->n_namesz == 4 && memcmp(nm, "GNU", 4) == 0) {
                    size_t len = nh->n_descsz < 32 ? nh->n_descsz : 32;
                    for (size_t k = 0; k < len; k++) {
                        snprintf(f->id + k * 2, 3, "%02x", ds[k]);
                    }
                }
                p = ds + ((nh->n_descsz + 3) & ~3u);
            }
        }
    }
    return 1;
}

PC_API int pc_version(void)
{
    return PC_VERSION;
}

PC_API int pc_module_find(const char *name, uint64_t *base, uint64_t *lo, uint64_t *hi, char *id, int idlen)
{
    pc_find f;
    memset(&f, 0, sizeof(f));
    f.want = name;
    dl_iterate_phdr(on_module, &f);
    if (!f.found) {
        return -1;
    }
    *base = f.base;
    *lo = f.lo;
    *hi = f.hi;
    if (id && idlen > 0) {
        snprintf(id, (size_t)idlen, "%s", f.id);
    }
    return 0;
}

PC_API void pc_module_add(uint64_t lo, uint64_t hi, int32_t id)
{
    pthread_mutex_lock(&gate);
    if (nmodules < PC_MODULES) {
        modules[nmodules].lo = lo;
        modules[nmodules].hi = hi;
        modules[nmodules].id = id;
        nmodules++;
    }
    pthread_mutex_unlock(&gate);
}

PC_API int pc_symbols(uint64_t base, uint64_t lo, uint64_t hi, int32_t nf, const uint32_t *start, const uint32_t *size,
    const uint8_t *flags, int32_t nc, const uint32_t *pc, const uint32_t *info)
{
    if (atomic_load(&running) || nf <= 0 || nc <= 0) {
        return -1;
    }
    mod_base = base;
    text_lo = lo;
    text_hi = hi;
    nfunc = nf;
    f_start = start;
    f_size = size;
    f_flags = flags;
    ncfi = nc;
    c_pc = pc;
    c_info = info;
    return 0;
}

PC_API int32_t *pc_segment_cell(void)
{
    return (int32_t *)&segment_cell;
}

static int install(void)
{
    if (handler_set) {
        return 0;
    }
    for (int s = SIGRTMAX - 1; s > SIGRTMIN + 4; s--) {
        struct sigaction old;
        if (sigaction(s, NULL, &old) != 0 || (old.sa_flags & SA_SIGINFO) || old.sa_handler != SIG_DFL) {
            continue;
        }
        struct sigaction sa;
        memset(&sa, 0, sizeof(sa));
        sa.sa_sigaction = on_signal;
        sa.sa_flags = SA_SIGINFO | SA_RESTART;
        sigfillset(&sa.sa_mask);
        sigdelset(&sa.sa_mask, SIGSEGV);
        sigdelset(&sa.sa_mask, SIGBUS);
        sigdelset(&sa.sa_mask, SIGILL);
        sigdelset(&sa.sa_mask, SIGFPE);
        if (sigaction(s, &sa, NULL) == 0) {
            signo = s;
            handler_set = 1;
            return 0;
        }
    }
    return -1;
}

PC_API int pc_start(void)
{
    if (atomic_load(&running)) {
        return 0;
    }
    if (nfunc <= 0) {
        return -1;
    }
    if (install() != 0) {
        return -2;
    }
    if (!slots) {
        void *p = mmap(NULL, sizeof(pc_slot) * PC_SLOTS, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_POPULATE, -1, 0);
        if (p == MAP_FAILED) {
            return -3;
        }
        slots = (pc_slot *)p;
    }
    if (!table) {
        table = (pc_entry *)calloc(PC_HASH, sizeof(pc_entry));
        if (!table) {
            return -4;
        }
    }
    atomic_store(&running, 1);
    sigset_t all, old;
    sigfillset(&all);
    pthread_sigmask(SIG_SETMASK, &all, &old);
    int rc = pthread_create(&drainer, NULL, drain_loop, NULL);
    pthread_sigmask(SIG_SETMASK, &old, NULL);
    if (rc != 0) {
        atomic_store(&running, 0);
        return -5;
    }
    drainer_on = 1;
    return 0;
}

PC_API int pc_attach(int32_t tid, int32_t group, int32_t period_us)
{
    if (!atomic_load(&running) || period_us < 1000) {
        return -1;
    }
    int free_at = -1;
    for (int i = 0; i < nthreads; i++) {
        if (threads[i].armed && threads[i].tid == tid) {
            return 1;
        }
        if (!threads[i].armed && free_at < 0) {
            free_at = i;
        }
    }
    if (free_at < 0) {
        if (nthreads >= PC_THREADS) {
            return -2;
        }
        free_at = nthreads++;
    }
    pc_thread *t = &threads[free_at];
    clockid_t clk = (clockid_t)(((unsigned int)~tid << 3) | 6);
    struct timespec now;
    if (clock_gettime(clk, &now) != 0) {
        return -3;
    }
    t->tid = tid;
    t->group = group;
    t->last_ns = (int64_t)now.tv_sec * 1000000000LL + now.tv_nsec;
    t->magic = PC_MAGIC;
    struct sigevent ev;
    memset(&ev, 0, sizeof(ev));
    ev.sigev_notify = SIGEV_THREAD_ID;
    ev.sigev_signo = signo;
    ev.sigev_value.sival_ptr = t;
    ev._sigev_un._tid = tid;
    int id = 0;
    if (syscall(SYS_timer_create, clk, &ev, &id) != 0) {
        return -100 - errno;
    }
    t->timer = (timer_t)(intptr_t)id;
    struct itimerspec it;
    it.it_interval.tv_sec = period_us / 1000000;
    it.it_interval.tv_nsec = (long)(period_us % 1000000) * 1000L;
    it.it_value = it.it_interval;
    t->armed = 1;
    if (syscall(SYS_timer_settime, id, 0, &it, NULL) != 0) {
        int e = errno;
        syscall(SYS_timer_delete, id);
        t->armed = 0;
        return -200 - e;
    }
    return 0;
}

PC_API void pc_detach(int32_t tid)
{
    for (int i = 0; i < nthreads; i++) {
        if (threads[i].armed && threads[i].tid == tid) {
            syscall(SYS_timer_delete, (int)(intptr_t)threads[i].timer);
            threads[i].armed = 0;
        }
    }
}

PC_API int pc_attached(int32_t *out, int32_t cap)
{
    int n = 0;
    for (int i = 0; i < nthreads; i++) {
        if (threads[i].armed && n < cap) {
            out[n++] = threads[i].tid;
        }
    }
    return n;
}

PC_API void pc_stop(void)
{
    for (int i = 0; i < nthreads; i++) {
        if (threads[i].armed) {
            syscall(SYS_timer_delete, (int)(intptr_t)threads[i].timer);
            threads[i].armed = 0;
        }
    }
    if (atomic_exchange(&running, 0) && drainer_on) {
        pthread_join(drainer, NULL);
        drainer_on = 0;
    }
    for (int i = 0; i < 1000 && atomic_load(&in_handler) > 0; i++) {
        usleep(100);
    }
    for (int i = 0; slots && i < PC_SLOTS; i++) {
        atomic_store(&slots[i].state, 0);
    }
}

PC_API int pc_snapshot(pc_row_cb cb, pc_stats *st)
{
    int rows = 0;
    pthread_mutex_lock(&gate);
    if (table) {
        for (int i = 0; i < PC_HASH; i++) {
            pc_entry *e = &table[i];
            if (e->used) {
                cb(e->group, e->segment, e->job, e->stage, e->detail, e->leaf, e->samples, e->ns);
                rows++;
            }
        }
        if (rows) {
            memset(table, 0, sizeof(pc_entry) * PC_HASH);
        }
        table_used = 0;
    }
    if (st) {
        int live = 0;
        for (int i = 0; i < nthreads; i++) {
            live += threads[i].armed ? 1 : 0;
        }
        st->signals = atomic_exchange(&st_signals, 0);
        st->dropped = atomic_exchange(&st_dropped, 0);
        st->handler_ns = atomic_exchange(&st_handler_ns, 0);
        st->processed = st_processed;
        st->unwound = st_unwound;
        st->guessed = st_guessed;
        st->broken = st_broken;
        st->overflow = st_overflow;
        st->drain_ns = st_drain_ns;
        st->threads = live;
        st->signo = signo;
        st_processed = st_unwound = st_guessed = st_broken = st_overflow = st_drain_ns = 0;
    }
    pthread_mutex_unlock(&gate);
    return rows;
}

PC_API void pc_raw(int32_t keep)
{
    pthread_mutex_lock(&gate);
    raw_n = 0;
    raw_keep = keep;
    pthread_mutex_unlock(&gate);
}

PC_API int pc_raw_read(pc_stack_cb cb)
{
    pthread_mutex_lock(&gate);
    int n = raw_n;
    for (int i = 0; i < n; i++) {
        cb(raw[i].group, raw[i].segment, raw[i].ns, raw[i].f, raw[i].n);
    }
    pthread_mutex_unlock(&gate);
    return n;
}
