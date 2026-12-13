#define _GNU_SOURCE
#include <pthread.h>
#include <stdint.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

#define PH_API __attribute__((visibility("default")))
#define PH_VERSION 1
#define PH_MAX_ANCHORS 64
#define PH_MAX_KINDS 64
#define PH_MAX_BIG 256
#define PH_MAX_DEPTH 6
#define PH_MAX_PARTS 64
#define PH_MAX_TOP 32
#define PH_UNKNOWN_CAP (1u << 16)
#define PH_TYPE_SLACK 65536

enum {
    F_GC_BASE,
    F_GC_KIND_SIZE,
    F_GC_GCOLLECT,
    F_GC_GC_NO,
    F_GC_DISABLE,
    F_GC_ENABLE,
    F_GC_IS_DISABLED,
    F_GC_ENUM_INNER,
    F_GC_IN_PROGRESS,
    F_GC_HEAP_SIZE,
    F_GC_FREE_BYTES,
    F_STOP_WORLD,
    F_START_WORLD,
    F_CLASS_FOR_EACH,
    F_CLASS_TRY_VTABLE,
    F_ROOT_DOMAIN,
    F_CLASS_GET_TYPE,
    F_TYPE_GET_NAME,
    F_MONO_FREE,
    F_CLASS_GET_IMAGE,
    F_IMAGE_GET_NAME,
    F_CLASS_IS_SUBCLASS,
    F_CLASS_FROM_TYPE,
    F_VTABLE_STATIC_DATA,
    F_GC_FOREACH_SECTION,
    F_COUNT
};

typedef void *(*f_base)(void *);
typedef int (*f_kind_size)(const void *, size_t *);
typedef void (*f_void)(void);
typedef uintptr_t (*f_word)(void);
typedef int (*f_int)(void);
typedef void (*f_enum_proc)(void *, size_t, void *);
typedef void (*f_enum)(f_enum_proc, void *);
typedef void (*f_class_cb)(void *, void *);
typedef void (*f_class_each)(f_class_cb, void *);
typedef void *(*f_ptr2)(void *, void *);
typedef void *(*f_ptr0)(void);
typedef void *(*f_ptr1)(void *);
typedef char *(*f_name)(void *);
typedef void (*f_free)(void *);
typedef const char *(*f_cname)(void *);
typedef int (*f_subclass)(void *, void *, int);
typedef void (*f_section_proc)(void *, void *, void *);
typedef void (*f_foreach_section)(void *, f_section_proc);

typedef struct {
    void *klass;
    uintptr_t vt;
    uint64_t mask;
    int mask_done;
    char *name;
    const char *image;
} ph_type;

typedef struct {
    int64_t gc_us;
    int64_t stop_us;
    int64_t refresh_us;
    int64_t enum_us;
    int64_t owners_us;
    int64_t names_us;
    int64_t objects;
    int64_t bytes;
    int64_t unknown_objects;
    int64_t unknown_bytes;
    int64_t unknown_distinct;
    int64_t unknown_overflow;
    int64_t types_total;
    int64_t types_seen;
    int64_t heap_bytes;
    int64_t free_bytes;
    int64_t retries;
    int64_t type_overflow;
    int64_t gc_no_before;
    int64_t gc_no_after;
} ph_census_stats;

typedef struct {
    int64_t roots;
    int64_t invalid_roots;
    int64_t objects;
    int64_t bytes;
    int64_t boundary;
    int64_t unknown;
    int64_t us;
    int64_t truncated;
} ph_part_stats;

typedef struct {
    int64_t refresh_us;
    int64_t refresh_stop_us;
    int64_t walk_us;
    int64_t visited;
    int64_t peak_stack;
    int64_t types_total;
    int64_t type_overflow;
    int64_t refreshed;
    int64_t visited_map_bytes;
    int64_t sections;
    int64_t sections_us;
    int64_t section_overflow;
} ph_walk_stats;

typedef void (*ph_row_cb)(const char *, const char *, int64_t, int64_t);
typedef void (*ph_kind_cb)(int32_t, int64_t, int64_t);
typedef void (*ph_unknown_cb)(uint64_t, int32_t, int64_t, int64_t);
typedef void (*ph_big_cb)(int32_t, int64_t, const char *, int64_t, const char *);
typedef void (*ph_top_cb)(int32_t, const char *, int64_t, int64_t);

static void *fn[F_COUNT];
static int ready;
static pthread_mutex_t gate = PTHREAD_MUTEX_INITIALIZER;
static char last_error[256];

static ph_type *types;
static int32_t ntypes;
static int32_t captypes;
static int64_t type_overflow;
static uintptr_t *vkeys;
static int32_t *vvals;
static size_t vcap;
static void *refresh_domain;
static int64_t last_refresh_ns;

static void **anchors[PH_MAX_ANCHORS];
static int32_t nanchors[PH_MAX_ANCHORS];

static int64_t *ccount;
static int64_t *cbytes;
static int32_t ccap;
static int64_t kind_count[PH_MAX_KINDS];
static int64_t kind_bytes[PH_MAX_KINDS];
static ph_census_stats cstats;

typedef struct {
    uintptr_t key;
    int32_t kind;
    int64_t count;
    int64_t bytes;
} ph_unknown;

static ph_unknown *unknowns;

typedef struct {
    uintptr_t addr;
    int64_t size;
    int32_t tidx;
    uintptr_t ref;
    int32_t ref_tidx;
    int64_t ref_size;
    int64_t ref_count;
} ph_target;

static ph_target levels[PH_MAX_DEPTH + 1][PH_MAX_BIG];
static int32_t nlevel[PH_MAX_DEPTH + 1];
static int32_t big_k;
static int32_t big_depth;
static uintptr_t big_addr[PH_MAX_BIG];
static int64_t big_size[PH_MAX_BIG];
static int32_t big_tidx[PH_MAX_BIG];
static int32_t big_n;
static uintptr_t tset_keys[PH_MAX_BIG * 4];
static int32_t tset_vals[PH_MAX_BIG * 4];
static uintptr_t tset_lo;
static uintptr_t tset_hi;
static int32_t cur_level;

static uintptr_t *static_keys;
static int32_t *static_vals;
static size_t static_cap;

static ph_part_stats part_stats[PH_MAX_PARTS];
static int32_t part_top_idx[PH_MAX_PARTS][PH_MAX_TOP];
static int64_t part_top_count[PH_MAX_PARTS][PH_MAX_TOP];
static int64_t part_top_bytes[PH_MAX_PARTS][PH_MAX_TOP];
static int32_t part_top_n[PH_MAX_PARTS];
static int32_t last_nparts;
static ph_walk_stats wstats;

static inline size_t mix(uintptr_t k)
{
    uint64_t x = (uint64_t)k;
    x ^= x >> 33;
    x *= 0xff51afd7ed558ccdULL;
    x ^= x >> 33;
    x *= 0xc4ceb9fe1a85ec53ULL;
    x ^= x >> 33;
    return (size_t)x;
}

static int64_t now_ns(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (int64_t)ts.tv_sec * 1000000000LL + ts.tv_nsec;
}

static void set_error(const char *s)
{
    strncpy(last_error, s, sizeof(last_error) - 1);
    last_error[sizeof(last_error) - 1] = 0;
}

static inline void *gc_base(void *p)
{
    return ((f_base)fn[F_GC_BASE])(p);
}

static inline int gc_kind(const void *p, size_t *sz)
{
    return ((f_kind_size)fn[F_GC_KIND_SIZE])(p, sz);
}

static int32_t vt_find(uintptr_t k)
{
    if (vcap == 0 || k == 0) {
        return -1;
    }
    size_t m = vcap - 1;
    size_t i = mix(k) & m;
    for (;;) {
        uintptr_t c = vkeys[i];
        if (c == k) {
            return vvals[i];
        }
        if (c == 0) {
            return -1;
        }
        i = (i + 1) & m;
    }
}

static void vt_put_nogrow(uintptr_t k, int32_t v)
{
    size_t m = vcap - 1;
    size_t i = mix(k) & m;
    while (vkeys[i] != 0 && vkeys[i] != k) {
        i = (i + 1) & m;
    }
    vkeys[i] = k;
    vvals[i] = v;
}

static int ensure_capacity(int32_t want)
{
    if (want <= captypes && (size_t)want * 2 <= vcap) {
        return 1;
    }
    int32_t ncap = captypes > 0 ? captypes : 65536;
    while (ncap < want) {
        ncap *= 2;
    }
    ph_type *nt = (ph_type *)realloc(types, (size_t)ncap * sizeof(ph_type));
    if (!nt) {
        set_error("out of memory for type table");
        return 0;
    }
    memset(nt + captypes, 0, (size_t)(ncap - captypes) * sizeof(ph_type));
    types = nt;
    captypes = ncap;
    size_t nv = vcap > 0 ? vcap : 131072;
    while (nv < (size_t)ncap * 2) {
        nv *= 2;
    }
    if (nv != vcap) {
        uintptr_t *nk = (uintptr_t *)calloc(nv, sizeof(uintptr_t));
        int32_t *nvv = (int32_t *)calloc(nv, sizeof(int32_t));
        if (!nk || !nvv) {
            free(nk);
            free(nvv);
            set_error("out of memory for vtable map");
            return 0;
        }
        free(vkeys);
        free(vvals);
        vkeys = nk;
        vvals = nvv;
        vcap = nv;
        for (int32_t i = 0; i < ntypes; i++) {
            vt_put_nogrow(types[i].vt, i);
        }
    }
    return 1;
}

static void on_class(void *klass, void *ud)
{
    (void)ud;
    if (!klass) {
        return;
    }
    void *vt = ((f_ptr2)fn[F_CLASS_TRY_VTABLE])(refresh_domain, klass);
    if (!vt) {
        return;
    }
    if (vt_find((uintptr_t)vt) >= 0) {
        return;
    }
    if (ntypes >= captypes || (size_t)(ntypes + 1) * 2 > vcap) {
        type_overflow++;
        return;
    }
    ph_type *t = &types[ntypes];
    t->klass = klass;
    t->vt = (uintptr_t)vt;
    t->mask = 0;
    t->mask_done = 0;
    t->name = NULL;
    t->image = NULL;
    vt_put_nogrow((uintptr_t)vt, ntypes);
    ntypes++;
}

static void refresh_stopped(void)
{
    refresh_domain = ((f_ptr0)fn[F_ROOT_DOMAIN])();
    ((f_class_each)fn[F_CLASS_FOR_EACH])(on_class, NULL);
    last_refresh_ns = now_ns();
}

static void ensure_name(int32_t idx)
{
    if (idx < 0 || idx >= ntypes) {
        return;
    }
    ph_type *t = &types[idx];
    if (t->name) {
        return;
    }
    void *mt = ((f_ptr1)fn[F_CLASS_GET_TYPE])(t->klass);
    char *n = mt ? ((f_name)fn[F_TYPE_GET_NAME])(mt) : NULL;
    t->name = strdup(n ? n : "?");
    if (n) {
        ((f_free)fn[F_MONO_FREE])(n);
    }
    void *img = ((f_ptr1)fn[F_CLASS_GET_IMAGE])(t->klass);
    t->image = img ? ((f_cname)fn[F_IMAGE_GET_NAME])(img) : NULL;
    if (!t->name) {
        t->name = (char *)"?";
    }
}

static const char *type_name(int32_t idx)
{
    ensure_name(idx);
    return (idx >= 0 && idx < ntypes && types[idx].name) ? types[idx].name : "?";
}

static uint64_t anchor_mask(int32_t idx)
{
    ph_type *t = &types[idx];
    if (t->mask_done) {
        return t->mask;
    }
    uint64_t m = 0;
    for (int a = 0; a < PH_MAX_ANCHORS; a++) {
        for (int32_t j = 0; j < nanchors[a]; j++) {
            void *ak = anchors[a][j];
            if (!ak) {
                continue;
            }
            if (ak == t->klass || ((f_subclass)fn[F_CLASS_IS_SUBCLASS])(t->klass, ak, 0)) {
                m |= (1ULL << a);
                break;
            }
        }
    }
    t->mask = m;
    t->mask_done = 1;
    return m;
}

static int stop_world_refresh(int64_t *stop_us, int64_t *refresh_us)
{
    if (!ensure_capacity(ntypes + PH_TYPE_SLACK)) {
        return 0;
    }
    int64_t a = now_ns();
    ((f_void)fn[F_STOP_WORLD])();
    int64_t b = now_ns();
    refresh_stopped();
    int64_t c = now_ns();
    ((f_void)fn[F_START_WORLD])();
    int64_t d = now_ns();
    if (stop_us) {
        *stop_us = (d - a) / 1000;
    }
    if (refresh_us) {
        *refresh_us = (c - b) / 1000;
    }
    return 1;
}

PH_API int ph_version(void)
{
    return PH_VERSION;
}

PH_API const char *ph_last_error(void)
{
    return last_error;
}

PH_API int ph_init(void **fns, int n)
{
    if (n < F_COUNT) {
        set_error("function table too short");
        return -1;
    }
    for (int i = 0; i < F_COUNT; i++) {
        if (!fns[i]) {
            char b[64];
            snprintf(b, sizeof b, "function %d missing", i);
            set_error(b);
            return i + 1;
        }
        fn[i] = fns[i];
    }
    ready = 1;
    return 0;
}

PH_API int ph_is_object(void *p)
{
    if (!ready || !p) {
        return 0;
    }
    return gc_base(p) == p;
}

PH_API int ph_types_refresh(int64_t *stop_us)
{
    if (!ready) {
        return -1;
    }
    if (pthread_mutex_trylock(&gate) != 0) {
        return -2;
    }
    int64_t r = 0;
    int ok = stop_world_refresh(stop_us, &r);
    pthread_mutex_unlock(&gate);
    return ok ? ntypes : -3;
}

PH_API int ph_anchor_set(int32_t id, void **monotypes, int32_t n)
{
    if (!ready || id < 0 || id >= PH_MAX_ANCHORS) {
        return -1;
    }
    if (pthread_mutex_trylock(&gate) != 0) {
        return -2;
    }
    free(anchors[id]);
    anchors[id] = NULL;
    nanchors[id] = 0;
    int32_t got = 0;
    if (n > 0) {
        anchors[id] = (void **)calloc((size_t)n, sizeof(void *));
        if (anchors[id]) {
            for (int32_t i = 0; i < n; i++) {
                void *k = monotypes[i] ? ((f_ptr1)fn[F_CLASS_FROM_TYPE])(monotypes[i]) : NULL;
                anchors[id][i] = k;
                if (k) {
                    got++;
                }
            }
            nanchors[id] = n;
        }
    }
    for (int32_t i = 0; i < ntypes; i++) {
        types[i].mask_done = 0;
    }
    pthread_mutex_unlock(&gate);
    return got;
}

static void unknown_add(uintptr_t key, int kind, size_t sz)
{
    size_t m = PH_UNKNOWN_CAP - 1;
    size_t i = mix(key) & m;
    for (size_t probes = 0; probes < 64; probes++) {
        ph_unknown *u = &unknowns[i];
        if (u->count == 0) {
            if ((uint64_t)cstats.unknown_distinct * 10 >= (uint64_t)PH_UNKNOWN_CAP * 7) {
                break;
            }
            u->key = key;
            u->kind = kind;
            u->count = 1;
            u->bytes = (int64_t)sz;
            cstats.unknown_distinct++;
            return;
        }
        if (u->key == key) {
            u->count++;
            u->bytes += (int64_t)sz;
            return;
        }
        i = (i + 1) & m;
    }
    cstats.unknown_overflow++;
}

static void big_offer(uintptr_t addr, int64_t sz, int32_t tidx)
{
    if (big_k <= 0) {
        return;
    }
    if (big_n < big_k) {
        int32_t i = big_n++;
        while (i > 0) {
            int32_t p = (i - 1) / 2;
            if (big_size[p] <= sz) {
                break;
            }
            big_addr[i] = big_addr[p];
            big_size[i] = big_size[p];
            big_tidx[i] = big_tidx[p];
            i = p;
        }
        big_addr[i] = addr;
        big_size[i] = sz;
        big_tidx[i] = tidx;
        return;
    }
    if (sz <= big_size[0]) {
        return;
    }
    int32_t i = 0;
    for (;;) {
        int32_t l = 2 * i + 1;
        int32_t r = l + 1;
        int32_t s = i;
        int64_t ssz = sz;
        if (l < big_n && big_size[l] < ssz) {
            s = l;
            ssz = big_size[l];
        }
        if (r < big_n && big_size[r] < ssz) {
            s = r;
        }
        if (s == i) {
            break;
        }
        big_addr[i] = big_addr[s];
        big_size[i] = big_size[s];
        big_tidx[i] = big_tidx[s];
        i = s;
    }
    big_addr[i] = addr;
    big_size[i] = sz;
    big_tidx[i] = tidx;
}

static void census_cb(void *obj, size_t sz, void *ud)
{
    (void)ud;
    uintptr_t vt = (*(uintptr_t *)obj) & ~(uintptr_t)7;
    int kind = gc_kind(obj, NULL);
    int ki = (kind >= 0 && kind < PH_MAX_KINDS) ? kind : PH_MAX_KINDS - 1;
    kind_count[ki]++;
    kind_bytes[ki] += (int64_t)sz;
    cstats.objects++;
    cstats.bytes += (int64_t)sz;
    int32_t idx = vt_find(vt);
    if (idx >= 0 && idx < ccap) {
        ccount[idx]++;
        cbytes[idx] += (int64_t)sz;
    } else {
        cstats.unknown_objects++;
        cstats.unknown_bytes += (int64_t)sz;
        unknown_add(vt, kind, sz);
    }
    big_offer((uintptr_t)obj, (int64_t)sz, idx);
}

static void tset_build(int32_t level)
{
    memset(tset_keys, 0, sizeof(tset_keys));
    tset_lo = UINTPTR_MAX;
    tset_hi = 0;
    size_t m = (size_t)(PH_MAX_BIG * 4) - 1;
    for (int32_t i = 0; i < nlevel[level]; i++) {
        uintptr_t a = levels[level][i].addr;
        size_t h = mix(a) & m;
        while (tset_keys[h] != 0 && tset_keys[h] != a) {
            h = (h + 1) & m;
        }
        tset_keys[h] = a;
        tset_vals[h] = i;
        if (a < tset_lo) {
            tset_lo = a;
        }
        if (a > tset_hi) {
            tset_hi = a;
        }
    }
}

static inline int32_t tset_find(uintptr_t a)
{
    size_t m = (size_t)(PH_MAX_BIG * 4) - 1;
    size_t h = mix(a) & m;
    for (;;) {
        uintptr_t k = tset_keys[h];
        if (k == a) {
            return tset_vals[h];
        }
        if (k == 0) {
            return -1;
        }
        h = (h + 1) & m;
    }
}

static void owners_cb(void *obj, size_t sz, void *ud)
{
    (void)ud;
    int kind = gc_kind(obj, NULL);
    if (kind == 0) {
        return;
    }
    uintptr_t o = (uintptr_t)obj;
    uintptr_t lo = tset_lo;
    uintptr_t span = tset_hi - tset_lo;
    int32_t self_t = vt_find((*(uintptr_t *)obj) & ~(uintptr_t)7);
    uintptr_t *p = (uintptr_t *)(o + (self_t >= 0 ? 16 : 0));
    uintptr_t *end = (uintptr_t *)(o + sz);
    for (; p < end; p++) {
        uintptr_t w = *p;
        if (w - lo > span) {
            continue;
        }
        int32_t t = tset_find(w);
        if (t < 0 || w == o) {
            continue;
        }
        ph_target *tg = &levels[cur_level][t];
        tg->ref_count++;
        if (tg->ref == 0) {
            tg->ref = o;
            tg->ref_size = (int64_t)sz;
            tg->ref_tidx = self_t;
        } else if (tg->ref_tidx < 0 && self_t >= 0) {
            tg->ref = o;
            tg->ref_size = (int64_t)sz;
            tg->ref_tidx = self_t;
        }
    }
}

static int32_t static_find(uintptr_t k)
{
    if (static_cap == 0 || k == 0) {
        return -1;
    }
    size_t m = static_cap - 1;
    size_t i = mix(k) & m;
    for (;;) {
        uintptr_t c = static_keys[i];
        if (c == k) {
            return static_vals[i];
        }
        if (c == 0) {
            return -1;
        }
        i = (i + 1) & m;
    }
}

static void static_build(void)
{
    size_t need = 1;
    while (need < (size_t)ntypes * 2 + 16) {
        need <<= 1;
    }
    if (need != static_cap) {
        free(static_keys);
        free(static_vals);
        static_keys = (uintptr_t *)calloc(need, sizeof(uintptr_t));
        static_vals = (int32_t *)calloc(need, sizeof(int32_t));
        static_cap = (static_keys && static_vals) ? need : 0;
        if (static_cap == 0) {
            return;
        }
    } else {
        memset(static_keys, 0, need * sizeof(uintptr_t));
    }
    size_t m = static_cap - 1;
    for (int32_t i = 0; i < ntypes; i++) {
        void *sd = ((f_ptr1)fn[F_VTABLE_STATIC_DATA])((void *)types[i].vt);
        if (!sd) {
            continue;
        }
        uintptr_t k = (uintptr_t)sd;
        size_t h = mix(k) & m;
        while (static_keys[h] != 0 && static_keys[h] != k) {
            h = (h + 1) & m;
        }
        static_keys[h] = k;
        static_vals[h] = i;
    }
}

static int emit_rows(ph_row_cb cb);
static int emit_kinds(ph_kind_cb cb);
static int emit_unknown(int32_t max, ph_unknown_cb cb);
static int emit_big(ph_big_cb cb);

PH_API int ph_census(int32_t top_k, int32_t depth, ph_census_stats *out, ph_row_cb rows, ph_kind_cb kinds,
                     ph_unknown_cb unknown, int32_t unknown_max, ph_big_cb big)
{
    if (!ready) {
        set_error("not initialised");
        return -1;
    }
    if (pthread_mutex_trylock(&gate) != 0) {
        set_error("busy");
        return -2;
    }
    int rc = 0;
    memset(&cstats, 0, sizeof(cstats));
    if (((f_int)fn[F_GC_IS_DISABLED])()) {
        set_error("collector is disabled, census needs a full collection");
        rc = -3;
        goto done;
    }
    if (!ensure_capacity(ntypes + PH_TYPE_SLACK)) {
        rc = -4;
        goto done;
    }
    if (ccap < captypes) {
        free(ccount);
        free(cbytes);
        ccount = (int64_t *)calloc((size_t)captypes, sizeof(int64_t));
        cbytes = (int64_t *)calloc((size_t)captypes, sizeof(int64_t));
        if (!ccount || !cbytes) {
            ccap = 0;
            set_error("out of memory for counters");
            rc = -4;
            goto done;
        }
        ccap = captypes;
    } else {
        memset(ccount, 0, (size_t)ccap * sizeof(int64_t));
        memset(cbytes, 0, (size_t)ccap * sizeof(int64_t));
    }
    if (!unknowns) {
        unknowns = (ph_unknown *)calloc(PH_UNKNOWN_CAP, sizeof(ph_unknown));
        if (!unknowns) {
            set_error("out of memory for unknown map");
            rc = -4;
            goto done;
        }
    } else {
        memset(unknowns, 0, PH_UNKNOWN_CAP * sizeof(ph_unknown));
    }
    memset(kind_count, 0, sizeof(kind_count));
    memset(kind_bytes, 0, sizeof(kind_bytes));
    big_k = top_k < 0 ? 0 : (top_k > PH_MAX_BIG ? PH_MAX_BIG : top_k);
    big_depth = depth < 0 ? 0 : (depth > PH_MAX_DEPTH ? PH_MAX_DEPTH : depth);
    big_n = 0;
    memset(nlevel, 0, sizeof(nlevel));
    type_overflow = 0;

    for (int attempt = 0; attempt < 3; attempt++) {
        int64_t t0 = now_ns();
        ((f_void)fn[F_GC_GCOLLECT])();
        int64_t t1 = now_ns();
        cstats.gc_us += (t1 - t0) / 1000;
        cstats.gc_no_before = (int64_t)((f_word)fn[F_GC_GC_NO])();
        ((f_void)fn[F_STOP_WORLD])();
        int64_t t2 = now_ns();
        if (((f_int)fn[F_GC_IN_PROGRESS])()) {
            ((f_void)fn[F_START_WORLD])();
            cstats.stop_us += (now_ns() - t2) / 1000;
            cstats.retries++;
            continue;
        }
        refresh_stopped();
        int64_t t3 = now_ns();
        cstats.refresh_us = (t3 - t2) / 1000;
        ((f_enum)fn[F_GC_ENUM_INNER])(census_cb, NULL);
        int64_t t4 = now_ns();
        cstats.enum_us = (t4 - t3) / 1000;
        if (big_k > 0 && big_depth > 0 && big_n > 0) {
            for (int32_t i = 0; i < big_n; i++) {
                ph_target *tg = &levels[0][i];
                memset(tg, 0, sizeof(*tg));
                tg->addr = big_addr[i];
                tg->size = big_size[i];
                tg->tidx = big_tidx[i];
                tg->ref_tidx = -1;
            }
            nlevel[0] = big_n;
            for (int32_t l = 0; l < big_depth; l++) {
                if (nlevel[l] == 0) {
                    break;
                }
                cur_level = l;
                tset_build(l);
                ((f_enum)fn[F_GC_ENUM_INNER])(owners_cb, NULL);
                if (l + 1 > big_depth - 1) {
                    break;
                }
                int32_t nn = 0;
                for (int32_t i = 0; i < nlevel[l] && nn < PH_MAX_BIG; i++) {
                    ph_target *tg = &levels[l][i];
                    if (tg->ref == 0 || tg->ref_tidx < 0) {
                        continue;
                    }
                    int dup = 0;
                    for (int32_t j = 0; j < nn; j++) {
                        if (levels[l + 1][j].addr == tg->ref) {
                            dup = 1;
                            break;
                        }
                    }
                    if (dup) {
                        continue;
                    }
                    ph_target *nt = &levels[l + 1][nn++];
                    memset(nt, 0, sizeof(*nt));
                    nt->addr = tg->ref;
                    nt->size = tg->ref_size;
                    nt->tidx = tg->ref_tidx;
                    nt->ref_tidx = -1;
                }
                nlevel[l + 1] = nn;
            }
        }
        int64_t t5 = now_ns();
        cstats.owners_us = (t5 - t4) / 1000;
        cstats.gc_no_after = (int64_t)((f_word)fn[F_GC_GC_NO])();
        ((f_void)fn[F_START_WORLD])();
        int64_t t6 = now_ns();
        cstats.stop_us += (t6 - t2) / 1000;
        rc = 1;
        break;
    }
    if (rc != 1) {
        set_error("a collection stayed in progress, census aborted");
        rc = -5;
        goto done;
    }
    rc = 0;
    {
        int64_t n0 = now_ns();
        int64_t seen = 0;
        for (int32_t i = 0; i < ntypes && i < ccap; i++) {
            if (ccount[i] > 0) {
                seen++;
                ensure_name(i);
            }
        }
        if (big_n > 0) {
            static_build();
            for (int32_t l = 0; l <= big_depth && l <= PH_MAX_DEPTH; l++) {
                for (int32_t i = 0; i < nlevel[l]; i++) {
                    ensure_name(levels[l][i].tidx);
                    ensure_name(levels[l][i].ref_tidx);
                }
            }
        }
        cstats.types_seen = seen;
        cstats.names_us = (now_ns() - n0) / 1000;
    }
    cstats.types_total = ntypes;
    cstats.type_overflow = type_overflow;
    cstats.heap_bytes = (int64_t)((f_word)fn[F_GC_HEAP_SIZE])();
    cstats.free_bytes = (int64_t)((f_word)fn[F_GC_FREE_BYTES])();
    emit_rows(rows);
    emit_kinds(kinds);
    emit_unknown(unknown_max, unknown);
    emit_big(big);
done:
    if (out) {
        *out = cstats;
    }
    pthread_mutex_unlock(&gate);
    return rc;
}

static int emit_rows(ph_row_cb cb)
{
    if (!cb || !ccount) {
        return 0;
    }
    int n = 0;
    for (int32_t i = 0; i < ntypes && i < ccap; i++) {
        if (ccount[i] <= 0) {
            continue;
        }
        cb(types[i].image ? types[i].image : "?", type_name(i), ccount[i], cbytes[i]);
        n++;
    }
    return n;
}

static int emit_kinds(ph_kind_cb cb)
{
    if (!cb) {
        return 0;
    }
    int n = 0;
    for (int32_t k = 0; k < PH_MAX_KINDS; k++) {
        if (kind_count[k] > 0) {
            cb(k, kind_count[k], kind_bytes[k]);
            n++;
        }
    }
    return n;
}

static int emit_unknown(int32_t max, ph_unknown_cb cb)
{
    if (!cb || !unknowns) {
        return 0;
    }
    int n = 0;
    int64_t floor_bytes = INT64_MAX;
    while (n < max) {
        int64_t best = -1;
        size_t bi = 0;
        for (size_t i = 0; i < PH_UNKNOWN_CAP; i++) {
            ph_unknown *u = &unknowns[i];
            if (u->count > 0 && u->bytes < floor_bytes && u->bytes > best) {
                best = u->bytes;
                bi = i;
            }
        }
        if (best < 0) {
            break;
        }
        ph_unknown *u = &unknowns[bi];
        cb((uint64_t)u->key, u->kind, u->count, u->bytes);
        floor_bytes = best;
        n++;
    }
    return n;
}

static int32_t level_index(int32_t level, uintptr_t addr)
{
    for (int32_t i = 0; i < nlevel[level]; i++) {
        if (levels[level][i].addr == addr) {
            return i;
        }
    }
    return -1;
}

static void append(char *buf, size_t cap, size_t *len, const char *s)
{
    size_t n = strlen(s);
    if (*len + n + 1 > cap) {
        n = cap - *len - 1;
    }
    memcpy(buf + *len, s, n);
    *len += n;
    buf[*len] = 0;
}

static int emit_big(ph_big_cb cb)
{
    if (!cb) {
        return 0;
    }
    int32_t order[PH_MAX_BIG];
    int32_t n = nlevel[0] > 0 ? nlevel[0] : big_n;
    for (int32_t i = 0; i < n; i++) {
        order[i] = i;
    }
    for (int32_t i = 1; i < n; i++) {
        int32_t v = order[i];
        int64_t sv = nlevel[0] > 0 ? levels[0][v].size : big_size[v];
        int32_t j = i - 1;
        while (j >= 0 && (nlevel[0] > 0 ? levels[0][order[j]].size : big_size[order[j]]) < sv) {
            order[j + 1] = order[j];
            j--;
        }
        order[j + 1] = v;
    }
    char chain[2048];
    for (int32_t r = 0; r < n; r++) {
        int32_t i = order[r];
        size_t len = 0;
        chain[0] = 0;
        if (nlevel[0] == 0) {
            cb(r, big_size[i], big_tidx[i] >= 0 ? type_name(big_tidx[i]) : "(non-object block)", -1, "");
            continue;
        }
        ph_target *tg = &levels[0][i];
        int32_t l = 0;
        ph_target *cur = tg;
        while (cur && cur->ref != 0) {
            char item[512];
            int32_t si = static_find(cur->ref);
            if (cur->ref_tidx >= 0) {
                snprintf(item, sizeof item, "%s%s", len ? " <- " : "", type_name(cur->ref_tidx));
            } else if (si >= 0) {
                snprintf(item, sizeof item, "%sstatic %s", len ? " <- " : "", type_name(si));
            } else {
                snprintf(item, sizeof item, "%sunmanaged block %lldB", len ? " <- " : "", (long long)cur->ref_size);
            }
            append(chain, sizeof chain, &len, item);
            if (cur->ref_tidx < 0 || l + 1 > big_depth - 1 || l + 1 > PH_MAX_DEPTH) {
                break;
            }
            int32_t ni = level_index(l + 1, cur->ref);
            if (ni < 0) {
                break;
            }
            l++;
            cur = &levels[l][ni];
        }
        if (cur && cur->ref != 0 && cur->ref_tidx >= 0 && l + 1 >= big_depth) {
            append(chain, sizeof chain, &len, " <- ...");
        }
        cb(r, tg->size, tg->tidx >= 0 ? type_name(tg->tidx) : "(non-object block)", tg->ref_count, chain);
    }
    return n;
}

typedef struct {
    uintptr_t *keys;
    size_t cap;
    size_t count;
} ph_set;

static int set_init(ph_set *s, size_t cap)
{
    s->keys = (uintptr_t *)calloc(cap, sizeof(uintptr_t));
    s->cap = s->keys ? cap : 0;
    s->count = 0;
    return s->keys != NULL;
}

static int set_grow(ph_set *s)
{
    size_t ncap = s->cap * 2;
    uintptr_t *nk = (uintptr_t *)calloc(ncap, sizeof(uintptr_t));
    if (!nk) {
        return 0;
    }
    size_t m = ncap - 1;
    for (size_t i = 0; i < s->cap; i++) {
        uintptr_t k = s->keys[i];
        if (k == 0) {
            continue;
        }
        size_t h = mix(k) & m;
        while (nk[h] != 0) {
            h = (h + 1) & m;
        }
        nk[h] = k;
    }
    free(s->keys);
    s->keys = nk;
    s->cap = ncap;
    return 1;
}

static inline int set_has(const ph_set *s, uintptr_t k)
{
    size_t m = s->cap - 1;
    size_t h = mix(k) & m;
    for (;;) {
        uintptr_t c = s->keys[h];
        if (c == k) {
            return 1;
        }
        if (c == 0) {
            return 0;
        }
        h = (h + 1) & m;
    }
}

static int set_add(ph_set *s, uintptr_t k)
{
    if ((s->count + 1) * 10 > s->cap * 7 && !set_grow(s)) {
        return -1;
    }
    size_t m = s->cap - 1;
    size_t h = mix(k) & m;
    for (;;) {
        uintptr_t c = s->keys[h];
        if (c == k) {
            return 0;
        }
        if (c == 0) {
            s->keys[h] = k;
            s->count++;
            return 1;
        }
        h = (h + 1) & m;
    }
}

typedef struct {
    uintptr_t *v;
    size_t n;
    size_t cap;
} ph_stack;

typedef struct {
    uintptr_t start;
    uintptr_t end;
    uint64_t *bits;
} ph_sect;

typedef struct {
    ph_sect *s;
    int32_t n;
    int32_t cap;
    int32_t last;
    int64_t bytes;
    int failed;
    ph_set extra;
    size_t count;
} ph_vis;

#define PH_SECT_CAP 65536

static void sect_collect(void *ud, void *start, void *end)
{
    ph_vis *v = (ph_vis *)ud;
    uintptr_t a = (uintptr_t)start;
    uintptr_t b = (uintptr_t)end;
    if (b <= a) {
        return;
    }
    if (v->n > 0 && v->s[v->n - 1].end == a) {
        v->s[v->n - 1].end = b;
        return;
    }
    if (v->n >= v->cap) {
        v->failed++;
        return;
    }
    ph_sect *x = &v->s[v->n++];
    x->start = a & ~(uintptr_t)15;
    x->end = b;
    x->bits = NULL;
}

static int sect_cmp(const void *a, const void *b)
{
    const ph_sect *x = (const ph_sect *)a;
    const ph_sect *y = (const ph_sect *)b;
    return (x->start < y->start) ? -1 : (x->start > y->start ? 1 : 0);
}

static int vis_prepare(ph_vis *v)
{
    memset(v, 0, sizeof(*v));
    v->s = (ph_sect *)calloc(PH_SECT_CAP, sizeof(ph_sect));
    if (!v->s) {
        return 0;
    }
    v->cap = PH_SECT_CAP;
    return 1;
}

static int vis_init(ph_vis *v)
{
    qsort(v->s, (size_t)v->n, sizeof(ph_sect), sect_cmp);
    for (int32_t i = 0; i < v->n; i++) {
        size_t granules = (size_t)((v->s[i].end - v->s[i].start + 15) >> 4);
        size_t words = (granules + 63) >> 6;
        v->s[i].bits = (uint64_t *)calloc(words ? words : 1, sizeof(uint64_t));
        if (!v->s[i].bits) {
            return 0;
        }
        v->bytes += (int64_t)(words * sizeof(uint64_t));
    }
    return set_init(&v->extra, 1u << 12);
}

static void vis_free(ph_vis *v)
{
    for (int32_t i = 0; i < v->n; i++) {
        free(v->s[i].bits);
    }
    free(v->s);
    free(v->extra.keys);
    memset(v, 0, sizeof(*v));
}

static inline uint64_t *vis_word(ph_vis *v, uintptr_t a, uint64_t *mask)
{
    int32_t i = v->last;
    if (i < v->n && a >= v->s[i].start && a < v->s[i].end) {
        size_t g = (a - v->s[i].start) >> 4;
        *mask = 1ULL << (g & 63);
        return &v->s[i].bits[g >> 6];
    }
    int32_t lo = 0;
    int32_t hi = v->n - 1;
    while (lo <= hi) {
        int32_t mid = (lo + hi) >> 1;
        if (a < v->s[mid].start) {
            hi = mid - 1;
        } else if (a >= v->s[mid].end) {
            lo = mid + 1;
        } else {
            v->last = mid;
            size_t g = (a - v->s[mid].start) >> 4;
            *mask = 1ULL << (g & 63);
            return &v->s[mid].bits[g >> 6];
        }
    }
    return NULL;
}

static inline int vis_has(ph_vis *v, uintptr_t a)
{
    uint64_t m;
    uint64_t *w = vis_word(v, a, &m);
    if (w) {
        return (*w & m) != 0;
    }
    return set_has(&v->extra, a);
}

static int vis_add(ph_vis *v, uintptr_t a)
{
    uint64_t m;
    uint64_t *w = vis_word(v, a, &m);
    if (w) {
        if (*w & m) {
            return 0;
        }
        *w |= m;
        v->count++;
        return 1;
    }
    int r = set_add(&v->extra, a);
    if (r > 0) {
        v->count++;
    }
    return r;
}

static int stack_push(ph_stack *s, uintptr_t x)
{
    if (s->n == s->cap) {
        size_t nc = s->cap ? s->cap * 2 : 65536;
        uintptr_t *nv = (uintptr_t *)realloc(s->v, nc * sizeof(uintptr_t));
        if (!nv) {
            return 0;
        }
        s->v = nv;
        s->cap = nc;
    }
    s->v[s->n++] = x;
    return 1;
}

static int emit_top(ph_top_cb cb);

PH_API int ph_walk(void **roots, const int32_t *starts, int32_t nparts, const uint64_t *stop_masks, const uint64_t *allow_masks,
                   int32_t max_ms, int64_t max_objects, int32_t top_n, int32_t refresh_sec, ph_part_stats *out, ph_walk_stats *ws,
                   ph_top_cb top)
{
    if (!ready) {
        set_error("not initialised");
        return -1;
    }
    if (nparts <= 0 || nparts > PH_MAX_PARTS) {
        set_error("bad part count");
        return -1;
    }
    if (pthread_mutex_trylock(&gate) != 0) {
        set_error("busy");
        return -2;
    }
    memset(&wstats, 0, sizeof(wstats));
    memset(part_stats, 0, sizeof(part_stats));
    memset(part_top_n, 0, sizeof(part_top_n));
    last_nparts = nparts;
    if (top_n > PH_MAX_TOP) {
        top_n = PH_MAX_TOP;
    }
    if (top_n < 0) {
        top_n = 0;
    }
    int rc = 0;
    int64_t *wcount = NULL;
    int64_t *wbytes = NULL;
    int32_t *touched = NULL;
    int32_t ntouched = 0;
    ph_vis vis;
    memset(&vis, 0, sizeof(vis));
    ph_stack st;
    memset(&st, 0, sizeof(st));
    int disabled = 0;

    int64_t tn = now_ns();
    int due = (ntypes == 0 || refresh_sec <= 0 || (tn - last_refresh_ns) / 1000000000LL >= refresh_sec);
    if ((due && !ensure_capacity(ntypes + PH_TYPE_SLACK)) || !vis_prepare(&vis)) {
        set_error("out of memory before the walk");
        rc = -4;
        goto done;
    }
    {
        int64_t a = now_ns();
        ((f_void)fn[F_STOP_WORLD])();
        int64_t b = now_ns();
        if (due) {
            refresh_stopped();
        }
        int64_t c = now_ns();
        ((f_foreach_section)fn[F_GC_FOREACH_SECTION])(&vis, sect_collect);
        int64_t d = now_ns();
        ((f_void)fn[F_START_WORLD])();
        int64_t e = now_ns();
        wstats.refresh_us = due ? (c - b) / 1000 : 0;
        wstats.sections_us = (d - c) / 1000;
        wstats.refresh_stop_us = (e - a) / 1000;
        wstats.refreshed = due;
        wstats.section_overflow = vis.failed;
    }
    wcount = (int64_t *)calloc((size_t)captypes, sizeof(int64_t));
    wbytes = (int64_t *)calloc((size_t)captypes, sizeof(int64_t));
    touched = (int32_t *)malloc((size_t)captypes * sizeof(int32_t));
    if (!wcount || !wbytes || !touched || !vis_init(&vis)) {
        set_error("out of memory for walk");
        rc = -4;
        goto done;
    }

    ((f_void)fn[F_GC_DISABLE])();
    disabled = 1;
    int64_t start = now_ns();
    int64_t deadline = start + (int64_t)(max_ms > 0 ? max_ms : 1000) * 1000000LL;
    int64_t total = 0;
    int stopped = 0;
    for (int32_t p = 0; p < nparts && !stopped; p++) {
        ph_part_stats *ps = &part_stats[p];
        int64_t pstart = now_ns();
        uint64_t stopm = stop_masks[p];
        uint64_t allowm = allow_masks[p];
        st.n = 0;
        for (int32_t r = starts[p]; r < starts[p + 1]; r++) {
            uintptr_t a = (uintptr_t)roots[r];
            if (a == 0) {
                continue;
            }
            ps->roots++;
            if ((a & 7) != 0 || gc_base((void *)a) != (void *)a) {
                ps->invalid_roots++;
                continue;
            }
            if (!stack_push(&st, a | 1)) {
                set_error("out of memory for stack");
                stopped = 1;
                break;
            }
        }
        int64_t tick = 0;
        while (st.n > 0 && !stopped) {
            uintptr_t e = st.v[--st.n];
            int is_root = (int)(e & 1);
            uintptr_t o = e & ~(uintptr_t)1;
            if (vis_has(&vis, o)) {
                continue;
            }
            uintptr_t vt = (*(uintptr_t *)o) & ~(uintptr_t)7;
            int32_t idx = vt_find(vt);
            if (idx < 0) {
                ps->unknown++;
                vis_add(&vis, o);
                continue;
            }
            uint64_t m = anchor_mask(idx);
            if (!is_root && (m & stopm) != 0 && (m & allowm) == 0) {
                ps->boundary++;
                continue;
            }
            if (vis_add(&vis, o) < 0) {
                set_error("out of memory for visited set");
                stopped = 1;
                break;
            }
            size_t sz = 0;
            int kind = gc_kind((void *)o, &sz);
            ps->objects++;
            ps->bytes += (int64_t)sz;
            total++;
            if (wcount[idx] == 0) {
                touched[ntouched++] = idx;
            }
            wcount[idx]++;
            wbytes[idx] += (int64_t)sz;
            if (kind != 0) {
                uintptr_t *q = (uintptr_t *)(o + 16);
                uintptr_t *end = (uintptr_t *)(o + sz);
                for (; q < end; q++) {
                    uintptr_t w = *q;
                    if (w < 65536 || (w & 7) != 0 || w == o) {
                        continue;
                    }
                    if (vis_has(&vis, w)) {
                        continue;
                    }
                    if (gc_base((void *)w) != (void *)w) {
                        continue;
                    }
                    if (!stack_push(&st, w)) {
                        set_error("out of memory for stack");
                        stopped = 1;
                        break;
                    }
                }
            }
            if ((int64_t)st.n > wstats.peak_stack) {
                wstats.peak_stack = (int64_t)st.n;
            }
            if (++tick >= 1024) {
                tick = 0;
                if (now_ns() > deadline || (max_objects > 0 && total >= max_objects)) {
                    ps->truncated = 1;
                    stopped = 1;
                }
            }
        }
        ps->us = (now_ns() - pstart) / 1000;
        int32_t tn2 = 0;
        for (int32_t k = 0; k < top_n; k++) {
            int64_t best = -1;
            int32_t bi = -1;
            for (int32_t t = 0; t < ntouched; t++) {
                int32_t ti = touched[t];
                if (wbytes[ti] > best) {
                    int taken = 0;
                    for (int32_t z = 0; z < tn2; z++) {
                        if (part_top_idx[p][z] == ti) {
                            taken = 1;
                            break;
                        }
                    }
                    if (!taken) {
                        best = wbytes[ti];
                        bi = ti;
                    }
                }
            }
            if (bi < 0) {
                break;
            }
            part_top_idx[p][tn2] = bi;
            part_top_count[p][tn2] = wcount[bi];
            part_top_bytes[p][tn2] = wbytes[bi];
            tn2++;
        }
        part_top_n[p] = tn2;
        for (int32_t t = 0; t < ntouched; t++) {
            wcount[touched[t]] = 0;
            wbytes[touched[t]] = 0;
        }
        ntouched = 0;
        if (stopped && !ps->truncated) {
            ps->truncated = 1;
        }
    }
    ((f_void)fn[F_GC_ENABLE])();
    disabled = 0;
    wstats.walk_us = (now_ns() - start) / 1000;
    wstats.visited = (int64_t)vis.count;
    wstats.visited_map_bytes = vis.bytes;
    wstats.sections = vis.n;
    rc = 0;
    emit_top(top);
done:
    if (disabled) {
        ((f_void)fn[F_GC_ENABLE])();
    }
    wstats.types_total = ntypes;
    wstats.type_overflow = type_overflow;
    vis_free(&vis);
    free(st.v);
    free(wcount);
    free(wbytes);
    free(touched);
    if (out) {
        memcpy(out, part_stats, sizeof(ph_part_stats) * (size_t)nparts);
    }
    if (ws) {
        *ws = wstats;
    }
    pthread_mutex_unlock(&gate);
    return rc;
}

static int emit_top(ph_top_cb cb)
{
    if (!cb) {
        return 0;
    }
    int n = 0;
    for (int32_t p = 0; p < last_nparts; p++) {
        for (int32_t k = 0; k < part_top_n[p]; k++) {
            cb(p, type_name(part_top_idx[p][k]), part_top_count[p][k], part_top_bytes[p][k]);
            n++;
        }
    }
    return n;
}
