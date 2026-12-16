// gpufinder: the OpenCL (GPU) version of cpufinder.c. Same arguments, same observation files, same output.
// Candidate positions are only the structure's chunk grid, searched outwards from 0,0. Needs an OpenCL driver
// (NVIDIA / AMD / Intel); no SDK. Build with the C# compiler that ships with Windows:
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe -optimize+ -platform:x64 -out:gpufinder.exe src\gpufinder.cs
// Run:
//   gpufinder obs=FILE r=BLOCKS y=Y0:Y1 [rot=0123] [grid=16] [phase=x,z] [spacing=34:26] [k=0] [maxs=0] [run=N]
// obs lines "dx dy dz lt:P|ge:P" are relative to the structure's START ORIGIN (grid=1: any reference block).
// phase = origin position inside the chunk for rotation 0 (rotated with the observations).
// run = candidates per work item; default 64 on NVIDIA, 128 elsewhere (measured).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

static class GpuFinder
{
    const string DLL = "OpenCL.dll";
    [DllImport(DLL)] static extern int clGetPlatformIDs(uint n, IntPtr[] p, out uint count);
    [DllImport(DLL)] static extern int clGetDeviceIDs(IntPtr p, ulong type, uint n, IntPtr[] d, out uint count);
    [DllImport(DLL)] static extern int clGetDeviceInfo(IntPtr d, uint what, IntPtr size, byte[] v, out IntPtr ret);
    [DllImport(DLL)] static extern IntPtr clCreateContext(IntPtr props, uint n, IntPtr[] d, IntPtr cb, IntPtr ud, out int err);
    [DllImport(DLL)] static extern IntPtr clCreateCommandQueue(IntPtr c, IntPtr d, ulong props, out int err);
    [DllImport(DLL)] static extern IntPtr clCreateProgramWithSource(IntPtr c, uint n, string[] src, IntPtr[] len, out int err);
    [DllImport(DLL)] static extern int clBuildProgram(IntPtr p, uint n, IntPtr[] d, string opts, IntPtr cb, IntPtr ud);
    [DllImport(DLL)] static extern int clGetProgramBuildInfo(IntPtr p, IntPtr d, uint what, IntPtr size, byte[] v, out IntPtr ret);
    [DllImport(DLL)] static extern IntPtr clCreateKernel(IntPtr p, string name, out int err);
    [DllImport(DLL)] static extern IntPtr clCreateBuffer(IntPtr c, ulong flags, IntPtr size, int[] host, out int err);
    [DllImport(DLL)] static extern int clSetKernelArg(IntPtr k, uint i, IntPtr size, ref IntPtr v);
    [DllImport(DLL)] static extern int clSetKernelArg(IntPtr k, uint i, IntPtr size, ref int v);
    [DllImport(DLL)] static extern int clEnqueueNDRangeKernel(IntPtr q, IntPtr k, uint dim, IntPtr[] off, IntPtr[] global, IntPtr[] local, uint n, IntPtr w, IntPtr e);
    [DllImport(DLL)] static extern int clEnqueueReadBuffer(IntPtr q, IntPtr b, uint block, IntPtr off, IntPtr size, int[] ptr, uint n, IntPtr w, IntPtr e);

    const string SRC = @"
#pragma OPENCL EXTENSION cl_khr_global_int32_base_atomics : enable
inline uint top24(int x, int y, int z) {      // first nextFloat() of RandomSource.create(Mth.getSeed(x,y,z)) * 2^24
    ulong v = (ulong)(long)as_int((uint)x * 3129871u) ^ (ulong)((long)z * 116129781L) ^ (ulong)(long)y;
    ulong l = v * (v * 42317861UL + 11UL);
    ulong s = ((ulong)((long)l >> 16) ^ 0x5DEECE66DUL) & 0xFFFFFFFFFFFFUL;
    return (uint)(((s * 0x5DEECE66DUL + 0xBUL) & 0xFFFFFFFFFFFFUL) >> 24);    // one LCG step
}
inline int chunk_of(int a, int sp, int lim) {  // a-th chunk that a structure may start in
    int q = a / lim, m = a % lim;
    if (m < 0) { q -= 1; m += lim; }
    return q * sp + m;
}
__kernel void find(__constant int4 *obs, __constant int *lim, int n, __constant int2 *phase,
                   int ax0, int az0, int y0, int rotmask, int grid, int sp, int splim, int kmax,
                   volatile __global int *count, __global int4 *hits, int ax1) {
    int a0 = ax0 + (int)get_global_id(0) * RUN, len = min(RUN, ax1 - a0), y = y0 + (int)get_global_id(2);
    int cz = chunk_of(az0 + (int)get_global_id(1), sp, splim);
    int m0 = a0 % splim; if (m0 < 0) m0 += splim;
    for (int r = 0; r < 4; r++) {
        if (!(rotmask & (1 << r))) continue;
        int z = cz * grid + phase[r].y, cx = chunk_of(a0, sp, splim), m = m0;
        __constant int4 *o0 = obs + r * n;
        for (int i = 0, k = 0, bad = 0; i < len; ) {
            int4 o = o0[k];                         // w: 0 = aged (U < p), 1 = not aged (U >= p)
            int x = cx * grid + phase[r].x;
            bool below = top24(x + o.x, y + o.y, z + o.z) < (uint)lim[k];
            bool dead = below == (o.w == 1) && ++bad > kmax;
            if (!dead && ++k < n) continue;
            if (!dead) {
                int h = atomic_inc(count);
                if (h < 4096) hits[h] = (int4)(x, y, z, r | (bad << 8));
            }
            i++; k = 0; bad = 0; cx++;
            if (++m == splim) { m = 0; cx += sp - splim; }
        }
    }
}";

    static void Check(int e, string what) { if (e != 0) throw new Exception(what + " failed: " + e); }

    static void Main(string[] args)
    {
        var a = new Dictionary<string, string> { { "rot", "0123" }, { "grid", "16" }, { "phase", "0,0" }, { "spacing", "0:0" }, { "k", "0" }, { "maxs", "0" } };
        foreach (var s in args) { var kv = s.Split(new[] { '=' }, 2); a[kv[0]] = kv[1]; }
        var inv = CultureInfo.InvariantCulture;

        // observations, rarest first
        var ob = new List<double[]>();            // dx dy dz ge passProb limit
        foreach (var line in File.ReadAllLines(a["obs"]))
        {
            var t = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (t.Length < 4 || t[0].StartsWith("#")) continue;
            bool ge = t[3].StartsWith("ge:");
            if (!ge && !t[3].StartsWith("lt:")) throw new Exception("kind not supported: " + t[3]);
            double p = (float)double.Parse(t[3].Substring(3), inv);
            ob.Add(new[] { double.Parse(t[0], inv), double.Parse(t[1], inv), double.Parse(t[2], inv), ge ? 1 : 0, ge ? 1 - p : p, Math.Ceiling(p * 16777216.0) });
        }
        ob.Sort((u, v) => u[4].CompareTo(v[4]));
        int n = ob.Count;
        double bits = 0; foreach (var o in ob) bits -= Math.Log(o[4], 2);
        var obs = new int[16 * n]; var lim = new int[n]; var phase = new int[8];
        var ph = a["phase"].Split(',');
        int px = int.Parse(ph[0]), pz = int.Parse(ph[1]);
        for (int r = 0; r < 4; r++)
        {
            for (int i = 0; i < n; i++)
            {
                int dx = (int)ob[i][0], dz = (int)ob[i][2];
                for (int q = 0; q < r; q++) { int t = dx; dx = -dz; dz = t; }
                int at = 4 * (r * n + i);
                obs[at] = dx; obs[at + 1] = (int)ob[i][1]; obs[at + 2] = dz; obs[at + 3] = (int)ob[i][3];
                lim[i] = (int)ob[i][5];
            }
            phase[2 * r] = px; phase[2 * r + 1] = pz;
            int tx = -pz; pz = px; px = tx;
        }

        int rotmask = 0; foreach (char c in a["rot"]) rotmask |= 1 << (c - '0');
        int rots = a["rot"].Length, grid = int.Parse(a["grid"]), kmax = int.Parse(a["k"]);
        var sp = a["spacing"].Split(':'); int spacing = int.Parse(sp[0]), splim = int.Parse(sp[1]);
        var ys = a["y"].Split(':'); int y0 = int.Parse(ys[0]), ny = int.Parse(ys[1]) - y0 + 1;
        long blocks = long.Parse(a["r"]);
        int rc = (int)((blocks + grid - 1) / grid);                    // candidates per half axis
        double maxs = double.Parse(a["maxs"], inv);
        if (spacing == 0) { spacing = 1; splim = 1; }
        Func<int, int> idx = c => { int q = c / spacing, m = c % spacing; if (m < 0) { q--; m += spacing; } return q * splim + Math.Min(m, splim); };
        int alo = idx(-rc), ahi = idx(rc);                             // allowed chunks only, [alo, ahi) per axis
        double space = (double)(ahi - alo) * (ahi - alo) * ny * rots;

        // OpenCL: first GPU
        uint cnt; var plats = new IntPtr[8]; Check(clGetPlatformIDs(8, plats, out cnt), "platforms");
        IntPtr dev = IntPtr.Zero; var devs = new IntPtr[4]; IntPtr len;
        for (int i = 0; i < cnt; i++)                      // laptops: take the NVIDIA/AMD card, not the Intel iGPU
        {
            uint nd; if (clGetDeviceIDs(plats[i], 4 /*GPU*/, 4, devs, out nd) != 0 || nd == 0) continue;
            var vendor = new byte[256]; clGetDeviceInfo(devs[0], 0x102C, (IntPtr)256, vendor, out len);
            if (dev == IntPtr.Zero || !Encoding.ASCII.GetString(vendor).Contains("Intel")) dev = devs[0];
        }
        if (dev == IntPtr.Zero) throw new Exception("no OpenCL GPU");
        var name = new byte[256]; clGetDeviceInfo(dev, 0x102B, (IntPtr)256, name, out len);
        int err;
        IntPtr ctx = clCreateContext(IntPtr.Zero, 1, new[] { dev }, IntPtr.Zero, IntPtr.Zero, out err); Check(err, "context");
        IntPtr queue = clCreateCommandQueue(ctx, dev, 0, out err); Check(err, "queue");
        IntPtr prog = clCreateProgramWithSource(ctx, 1, new[] { SRC }, null, out err); Check(err, "program");
        var vn = new byte[256]; clGetDeviceInfo(dev, 0x102C, (IntPtr)256, vn, out len);
        // candidates per work item, measured: best on NVIDIA 64, on AMD 128 or more
        int run = a.ContainsKey("run") ? int.Parse(a["run"]) : Encoding.ASCII.GetString(vn).Contains("NVIDIA") ? 64 : 128;
        if (clBuildProgram(prog, 1, new[] { dev }, "-D RUN=" + run, IntPtr.Zero, IntPtr.Zero) != 0)
        {
            var log = new byte[20000]; clGetProgramBuildInfo(prog, dev, 0x1183, (IntPtr)log.Length, log, out len);
            throw new Exception("kernel build:\n" + Encoding.ASCII.GetString(log, 0, (int)len));
        }
        IntPtr kernel = clCreateKernel(prog, "find", out err); Check(err, "kernel");

        const ulong COPY = 32 | 4, RW = 1 | 32;     // COPY_HOST_PTR | READ_ONLY, READ_WRITE | COPY_HOST_PTR
        IntPtr bObs = clCreateBuffer(ctx, COPY, (IntPtr)(4 * obs.Length), obs, out err); Check(err, "obs");
        IntPtr bLim = clCreateBuffer(ctx, COPY, (IntPtr)(4 * n), lim, out err); Check(err, "lim");
        IntPtr bPh = clCreateBuffer(ctx, COPY, (IntPtr)32, phase, out err); Check(err, "phase");
        var zero = new int[1]; IntPtr bCount = clCreateBuffer(ctx, RW, (IntPtr)4, zero, out err); Check(err, "count");
        var hitBuf = new int[4 * 4096]; IntPtr bHits = clCreateBuffer(ctx, RW, (IntPtr)(4 * hitBuf.Length), hitBuf, out err); Check(err, "hits");

        Action<uint, IntPtr> ab = (i, b) => Check(clSetKernelArg(kernel, i, (IntPtr)IntPtr.Size, ref b), "arg " + i);
        Action<uint, int> ai = (i, v) => Check(clSetKernelArg(kernel, i, (IntPtr)4, ref v), "arg " + i);
        ab(0, bObs); ab(1, bLim); ai(2, n); ab(3, bPh); ai(6, y0); ai(7, rotmask); ai(8, grid); ai(9, spacing); ai(10, splim); ai(11, kmax); ab(12, bCount); ab(13, bHits);

        // tile edge so that one dispatch is about 2^28 candidates (short enough for the Windows GPU watchdog)
        int tile = 64; while (tile < 16384 && (double)tile * tile * 4 * ny * rots < 2e9) tile *= 2;
        Console.WriteLine("{0} | {1} observations, {2:F1} bits | area +-{3:N0} blocks, grid {4}, {5} heights, {6} rotation(s): {7:E2} positions (2^{8:F1})",
            Encoding.ASCII.GetString(name).TrimEnd('\0'), n, bits, blocks, grid, ny, rots, space, Math.Log(space, 2));

        var watch = Stopwatch.StartNew(); double searched = 0, last = 0; int found = 0; bool stopped = false;
        int rings = (Math.Max(-alo, ahi) + tile - 1) / tile;
        for (int ring = 0; ring < rings && !stopped; ring++)
            for (int i = -ring - 1; i <= ring && !stopped; i++)
                for (int j = -ring - 1; j <= ring; j++)
                {
                    if (!(i == -ring - 1 || i == ring || j == -ring - 1 || j == ring)) continue;
                    int cx0 = Math.Max(i * tile, alo), cx1 = Math.Min((i + 1) * tile, ahi), cz0 = Math.Max(j * tile, alo), cz1 = Math.Min((j + 1) * tile, ahi);
                    if (cx0 >= cx1 || cz0 >= cz1) continue;
                    ai(4, cx0); ai(5, cz0); ai(14, cx1);
                    Check(clEnqueueNDRangeKernel(queue, kernel, 3, null, new[] { (IntPtr)((cx1 - cx0 + run - 1) / run), (IntPtr)(cz1 - cz0), (IntPtr)ny }, null, 0, IntPtr.Zero, IntPtr.Zero), "run");
                    var c = new int[1]; Check(clEnqueueReadBuffer(queue, bCount, 1, IntPtr.Zero, (IntPtr)4, c, 0, IntPtr.Zero, IntPtr.Zero), "read");
                    searched += (double)(cx1 - cx0) * (cz1 - cz0) * ny * rots;
                    if (c[0] > found)
                    {
                        Check(clEnqueueReadBuffer(queue, bHits, 1, IntPtr.Zero, (IntPtr)(4 * hitBuf.Length), hitBuf, 0, IntPtr.Zero, IntPtr.Zero), "read hits");
                        for (int h = found; h < Math.Min(c[0], 4096) && h < found + 20; h++)
                            Console.WriteLine("HIT x={0} y={1} z={2} rot={3} wrong={4} after {5:F1}s", hitBuf[4 * h], hitBuf[4 * h + 1], hitBuf[4 * h + 2], hitBuf[4 * h + 3] & 255, hitBuf[4 * h + 3] >> 8, watch.Elapsed.TotalSeconds);
                        found = c[0];
                    }
                    double el = watch.Elapsed.TotalSeconds;
                    if (el - last > 30) { last = el; Console.WriteLine("  {0:F0}s: {1:P1} done, {2:E2}/s, radius about {3:N0}", el, searched / space, searched / el, (long)(ring + 1) * tile * grid * spacing / splim); Console.Out.Flush(); }
                    if (maxs > 0 && el > maxs) { stopped = true; break; }
                }
        double total = watch.Elapsed.TotalSeconds;
        Console.WriteLine("{0} {1:F1}s: {2:E3} positions, {3:E3}/s, {4} candidate(s)", stopped ? "STOPPED after" : "searched in", total, searched, searched / total, found);
    }
}
