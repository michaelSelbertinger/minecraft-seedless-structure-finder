/* cpufinder: find where in a Minecraft world a structure stands, from block "aging" observations alone.
 *
 * Every block position (x, y, z) has one fixed roll U in [0, 1), the same in every world:
 * the first nextFloat() of RandomSource.create(Mth.getSeed(x, y, z)). Structure processors (village
 * mossy cobblestone, ruined-portal crying obsidian, ancient-city cracked bricks, ...) compare U with
 * a probability. This program tries every candidate position of the structure and keeps those where
 * all observed blocks agree. No world seed needed. See docs/how-it-works.md.
 *
 * Build (needs clang or gcc, vector extensions; -march=native gives AVX-512/AVX2 speed):
 *   zig cc -O3 -march=native src/cpufinder.c -o cpufinder          (Linux: add -lm -lpthread with gcc/clang)
 *
 * Run:
 *   cpufinder obs=FILE r=BLOCKS y=Y0:Y1 [rot=0123] [grid=16] [phase=x,z] [spacing=34:26] [k=0] [maxs=0] [threads=0]
 *
 * Observation file, one block per line, offsets from the structure's START ORIGIN:
 *   dx dy dz lt:P     this block IS aged   (U <  P)  e.g. mossy cobblestone, P = 0.1
 *   dx dy dz ge:P     this block is NOT aged (U >= P) e.g. plain cobblestone
 * Lines that do not parse (for example # comments) are skipped.
 */
#if !defined(_WIN32) && !defined(_POSIX_C_SOURCE)
#define _POSIX_C_SOURCE 200809L   /* clock_gettime, sysconf */
#endif
#include <math.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#ifdef _WIN32
#include <windows.h>
typedef CRITICAL_SECTION Lock;
typedef HANDLE Thread;
#define LOCK_INIT(l) InitializeCriticalSection(l)
#define LOCK(l) EnterCriticalSection(l)
#define UNLOCK(l) LeaveCriticalSection(l)
static LARGE_INTEGER freq, start;
static void clock_init(void) { QueryPerformanceFrequency(&freq); QueryPerformanceCounter(&start); }
static double now(void) { LARGE_INTEGER t; QueryPerformanceCounter(&t); return (double)(t.QuadPart - start.QuadPart) / freq.QuadPart; }
static int cpu_count(void) { SYSTEM_INFO si; GetSystemInfo(&si); return (int)si.dwNumberOfProcessors; }
static void work(void);
static DWORD WINAPI thread_main(LPVOID p) { (void)p; work(); return 0; }
static void spawn(Thread *t) { *t = CreateThread(0, 0, thread_main, 0, 0, 0); }
static void join(Thread t) { WaitForSingleObject(t, INFINITE); }
#else
#include <pthread.h>
#include <time.h>
#include <unistd.h>
typedef pthread_mutex_t Lock;
typedef pthread_t Thread;
#define LOCK_INIT(l) pthread_mutex_init(l, 0)
#define LOCK(l) pthread_mutex_lock(l)
#define UNLOCK(l) pthread_mutex_unlock(l)
static struct timespec start;
static void clock_init(void) { clock_gettime(CLOCK_MONOTONIC, &start); }
static double now(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return (t.tv_sec - start.tv_sec) + (t.tv_nsec - start.tv_nsec) * 1e-9; }
static int cpu_count(void) { return (int)sysconf(_SC_NPROCESSORS_ONLN); }
static void work(void);
static void *thread_main(void *p) { (void)p; work(); return 0; }
static void spawn(Thread *t) { pthread_create(t, 0, thread_main, 0); }
static void join(Thread t) { pthread_join(t, 0); }
#endif

typedef uint64_t vu __attribute__((vector_size(64)));
typedef int64_t vi __attribute__((vector_size(64)));
#define MUL 0x5DEECE66DULL
#define MASK 0xFFFFFFFFFFFFULL
#define TILE 512
#define MAXOBS 4096

typedef struct { int64_t dx, dy, dz, ge; uint64_t lim; double pass; } Obs;
static Obs ob[4][MAXOBS];                      /* one copy per rotation */
static int n, rc, ny, ylo, rotmask, grid = 16, sp, splim, kmax, phase[4][2], tile = TILE, rings;
static double space, allowed = 1, searched, maxs, last_print;
static long long found;
static Lock lock;
static int ring = 0, ti = -1, tj = -1, stopped;

/* U * 2^24 for (x, y, z): Mth.getSeed -> LegacyRandomSource scramble -> one LCG step -> top 24 bits.
 * The scalar and the 8-lane version share this body (T = signed, U = unsigned lane type, SX = x * 3129871 as int32). */
#define TOP24(T, U, SX)                                                                       \
    T a = SX;                                               /* int overflow of x*3129871 */   \
    U v = (U)(a ^ (z * 116129781) ^ y);                                                       \
    U l = v * (v * 42317861ULL + 11ULL);                                                      \
    U s = ((U)((T)l >> 16) ^ MUL) & MASK;                                                     \
    U lo = s & 0xFFFFFFULL, hi = s >> 24;               /* 48-bit multiply without overflow */ \
    return (((lo * 0xECE66DULL + 0xBULL) >> 24) + hi * 0xECE66DULL + lo * 0x5DEULL) & 0xFFFFFFULL;
static inline vu top24(vi x, vi y, vi z) { TOP24(vi, vu, (vi)((vu)(x * 3129871) << 32) >> 32) }
static inline uint64_t top24s(int64_t x, int64_t y, int64_t z) {
    TOP24(int64_t, uint64_t, (int64_t)(int32_t)((uint32_t)x * 3129871u))
}

/* next tile in square rings around 0,0 (so spawn is searched first) */
static int next_tile(int *i, int *j) {
    for (; ring < rings; ring++, ti = -ring - 1, tj = -ring - 1) {
        for (; ti <= ring; ti++, tj = -ring - 1) {
            for (; tj <= ring; tj++) {
                if (!(ti == -ring - 1 || ti == ring || tj == -ring - 1 || tj == ring)) continue;
                *i = ti; *j = tj++; return 1;
            }
        }
    }
    return 0;
}

/* structures only start in the first `splim` chunks of every `sp`-chunk region */
static int allowed_chunk(int c) { return sp == 0 || ((c % sp) + sp) % sp < splim; }

static void work(void) {
    const vi lane = {0, 1, 2, 3, 4, 5, 6, 7};
    for (;;) {
        int i, j;
        LOCK(&lock);
        int more = !stopped && next_tile(&i, &j);
        UNLOCK(&lock);
        if (!more) return;
        int cx0 = i * tile < -rc ? -rc : i * tile, cx1 = (i + 1) * tile > rc ? rc : (i + 1) * tile;
        int cz0 = j * tile < -rc ? -rc : j * tile, cz1 = (j + 1) * tile > rc ? rc : (j + 1) * tile;
        if (cx0 >= cx1 || cz0 >= cz1) continue;
        int64_t xs[TILE + 8];
        int nx = 0, nz = 0;
        for (int c = cx0; c < cx1; c++) if (allowed_chunk(c)) xs[nx++] = c;
        for (int c = nx; c < nx + 8; c++) xs[c] = 0;
        for (int cz = cz0; cz < cz1; cz++) {
            if (!allowed_chunk(cz)) continue;
            nz++;
            for (int y = ylo; y < ylo + ny; y++)
                for (int r = 0; r < 4; r++) {
                    if (!(rotmask >> r & 1)) continue;
                    const Obs *o = ob[r];
                    int64_t z = (int64_t)cz * grid + phase[r][1], px = phase[r][0];
                    int pre = kmax == 0 ? (n < 2 ? n : 2) : 0;              /* observations tested 8 at a time */
                    for (int c = 0; c < nx; c += 8) {
                        vi x;
                        memcpy(&x, xs + c, sizeof x);
                        x = x * (int64_t)grid + px;
                        vi alive = lane + (int64_t)c < (int64_t)nx;
                        for (int k = 0; k < pre; k++) {
                            vi below = top24(x + o[k].dx, (vi){0} + (y + o[k].dy), (vi){0} + (z + o[k].dz)) < (vu){0} + o[k].lim;
                            alive &= o[k].ge ? ~below : below;
                        }
#ifdef __clang__
                        if (!__builtin_reduce_or(alive)) continue;
#else
                        { int any = 0; for (int q = 0; q < 8; q++) any |= alive[q] != 0; if (!any) continue; }
#endif
                        for (int q = 0; q < 8; q++) {
                            if (!alive[q]) continue;
                            int bad = 0, k = pre;
                            for (; k < n; k++)                              /* survivors: remaining observations, one by one */
                                if ((top24s(x[q] + o[k].dx, y + o[k].dy, z + o[k].dz) < o[k].lim) == o[k].ge && ++bad > kmax) break;
                            if (k < n) continue;
                            LOCK(&lock);
                            if (found++ < 20)
                                printf("HIT x=%lld y=%d z=%lld rot=%d wrong=%d after %.1fs\n",
                                       (long long)x[q], y, (long long)z, r, bad, now());
                            fflush(stdout);
                            UNLOCK(&lock);
                        }
                    }
                }
        }
        LOCK(&lock);
        searched += (double)nx * nz * ny * __builtin_popcount(rotmask);
        double el = now();
        if (el - last_print > 30) {
            last_print = el;
            printf("  %.0fs: %.1f%% done, %.2e/s\n", el, 100 * searched / space, searched / el);
            fflush(stdout);
        }
        if (maxs > 0 && el > maxs) stopped = 1;
        UNLOCK(&lock);
    }
}

static int cmp(const void *a, const void *b) {          /* rarest observation first: most candidates die on it */
    double d = ((const Obs *)a)->pass - ((const Obs *)b)->pass;
    return d < 0 ? -1 : d > 0;
}

int main(int argc, char **argv) {
    const char *file = 0, *rot = "0123";
    long long blocks = 0;
    int px = 0, pz = 0, y1 = 0, threads = 0;
    for (int i = 1; i < argc; i++) {
        char *v = strchr(argv[i], '=');
        if (!v) continue;
        *v++ = 0;
        const char *key = argv[i];
        if (!strcmp(key, "obs")) file = v;
        else if (!strcmp(key, "r")) blocks = atoll(v);
        else if (!strcmp(key, "y")) sscanf(v, "%d:%d", &ylo, &y1);
        else if (!strcmp(key, "rot")) rot = v;
        else if (!strcmp(key, "grid")) grid = atoi(v);
        else if (!strcmp(key, "phase")) sscanf(v, "%d,%d", &px, &pz);
        else if (!strcmp(key, "spacing")) sscanf(v, "%d:%d", &sp, &splim);
        else if (!strcmp(key, "k")) kmax = atoi(v);
        else if (!strcmp(key, "maxs")) maxs = atof(v);
        else if (!strcmp(key, "threads")) threads = atoi(v);
    }
    if (!file || !blocks) {
        puts("usage: cpufinder obs=FILE r=BLOCKS y=Y0:Y1 [rot=0123 grid=16 phase=x,z spacing=34:26 k=0 maxs=0 threads=0]");
        return 1;
    }
    FILE *f = fopen(file, "r");
    if (!f) { puts("cannot open observations"); return 1; }
    char line[256], kind[32];
    double bits = 0;
    while (n < MAXOBS && fgets(line, sizeof line, f)) {
        int dx, dy, dz;
        if (sscanf(line, "%d %d %d %31s", &dx, &dy, &dz, kind) != 4) continue;
        int ge = !strncmp(kind, "ge:", 3);
        if (!ge && strncmp(kind, "lt:", 3)) { printf("kind not supported: %s\n", kind); return 1; }
        double p = (float)atof(kind + 3);
        ob[0][n++] = (Obs){dx, dy, dz, ge, (uint64_t)ceil(p * 16777216.0), ge ? 1 - p : p};
    }
    fclose(f);
    if (!n) { puts("no observations read"); return 1; }
    qsort(ob[0], n, sizeof(Obs), cmp);
    for (int i = 0; i < n; i++) bits -= log2(ob[0][i].pass);
    for (int r = 0; r < 4; r++) {                         /* rotation r: (dx, dz) -> (-dz, dx), applied r times */
        phase[r][0] = px; phase[r][1] = pz;
        int t = -pz; pz = px; px = t;
        if (r) for (int i = 0; i < n; i++) {
            Obs o = ob[r - 1][i];
            int64_t dx = o.dx; o.dx = -o.dz; o.dz = dx;
            ob[r][i] = o;
        }
    }
    for (const char *c = rot; *c; c++) rotmask |= 1 << (*c - '0');
    ny = y1 - ylo + 1;
    rc = (int)((blocks + grid - 1) / grid);
    if (sp) allowed = ((double)splim / sp) * ((double)splim / sp);
    space = 4.0 * rc * rc * ny * __builtin_popcount(rotmask) * allowed;
    rings = (rc + tile - 1) / tile;
    if (!threads) threads = cpu_count();
    if (threads > 64) threads = 64;
    if (threads < 1) threads = 1;
    printf("CPU, %d threads | %d observations, %.1f bits | area +-%lld blocks, grid %d, %d heights, %d rotation(s): %.2e positions (2^%.1f)\n",
           threads, n, bits, blocks, grid, ny, __builtin_popcount(rotmask), space, log2(space));
    LOCK_INIT(&lock);
    clock_init();
    Thread h[64];
    for (int i = 0; i < threads; i++) spawn(&h[i]);
    for (int i = 0; i < threads; i++) join(h[i]);
    double total = now();
    printf("%s %.1fs: %.3e positions, %.3e/s, %lld candidate(s)\n", stopped ? "STOPPED after" : "searched in", total, searched, searched / total, found);
    return 0;
}
