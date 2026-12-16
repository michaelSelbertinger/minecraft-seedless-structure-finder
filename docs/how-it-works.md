# How it works

The short version: **the game decides which blocks of a structure get "aged" using a random number that depends only on the block's coordinates, not on the world seed.** So the aging pattern is a fingerprint of position, identical in every world, and a search over positions can match it.

This page explains `U`, where it is used, how a search uses it, and why the search is fast.

1. [The position roll U](#the-position-roll-u)
2. [Where U is used](#where-u-is-used)
3. [From footage to observations](#from-footage-to-observations)
4. [The search](#the-search)
5. [Why it is fast](#why-it-is-fast)
6. [What was checked](#what-was-checked)
7. [Reference implementation and self-check](#reference-implementation-and-self-check)

## The position roll U

When a structure is generated from a template (villages, ruined portals, ancient cities, ...), the template's blocks go through *processors*: small rules such as "replace cobblestone with mossy cobblestone with probability 10 %". Processors need a random source. The game gives them one seeded from the block position:

```java
// Mth.getSeed(x, y, z)
long l = (long)(x * 3129871) ^ (long)z * 116129781L ^ (long)y;   // x * 3129871 overflows as an int
l = l * l * 42317861L + l * 11L;
return l >> 16;

// per block, inside the processor
RandomSource random = RandomSource.create(Mth.getSeed(pos));
if (random.nextFloat() < probability) { /* replace the block */ }
```

`RandomSource.create(seed)` is Java's classic 48-bit linear congruential generator. Its first `nextFloat()` is one LCG step, top 24 bits, divided by 2^24. Call that value **U(x, y, z)**:

```text
s = (seed ^ 0x5DEECE66D) & (2^48 - 1)
s = (s * 0x5DEECE66D + 0xB) & (2^48 - 1)
U = (s >> 24) / 2^24
```

![Reading one wall: five blocks of a village house with their U values](img/reading-one-wall.png)

Nothing in there depends on the world seed. For example `U(0, 64, 0) = 0.970275` in every world that has ever existed. A block aged by a rule "if `nextFloat() < 0.1`" is aged exactly when `U < 0.1` at its coordinates.

(Processors that must roll several times in a row, such as farm crops, advance the same generator; the finders here only use the first roll.)

## Where U is used

Position-only seeding applies to every structure piece that is placed from a template with processors. The measured list, with the number of blocks checked for each, is in the [README](../README.md#where-it-works). The rules come from the game's processor lists (`data/minecraft/worldgen/processor_list/`).

When a list has several random rules for the same input block (crops, copper bulbs, gravel), only the first one is decided by `U`; the later ones use further rolls of the same generator, which the finders here do not evaluate.

What does **not** work: structures built by feature code with the decoration random (dungeons and their spawners, mineshafts, strongholds, nether fortresses, desert and jungle temples, ocean monuments). Their randomness comes from the world seed.

## From footage to observations

The finder needs two things from you: a **reference point** and a list of **observed blocks** relative to it.

1. Recognise the building (for example a plains village house) and load its public template from the game's jar. That gives you the layout of every block.
2. Map what you see onto template coordinates: this is the cobblestone block at template position (-46, 10, -8), and it is mossy.
3. Write each block as `dx dy dz lt:P` (aged) or `dx dy dz ge:P` (not aged), with `P` the probability of the rule that governs that piece.
4. The offsets are relative to the structure's **start origin**:
   - villages: the meeting point, always on a chunk corner;
   - ancient cities: y = -52, at a fixed offset from a chunk corner (`phase=-13,-20`).

Plain cobblestone counts as much as mossy stone: "this block is not aged" is also information (a little less, because it is the likely outcome). The program prints the total in bits.

## The search

Unknowns: the origin `(x, y, z)` and one of four rotations. A rotation turns template offsets `(dx, dz)` into `(-dz, dx)`, applied up to three times.

For every candidate the finder evaluates `U` at `origin + rotated offset` for each observation and checks the rule. A candidate survives only if all observations agree. Three details make this practical:

- **Rarest observation first.** Observations are sorted by their pass probability: an aged block at `P = 0.1` removes 90 % of the candidates at once, a non-aged one only 10 %. Most candidates die after one or two hash evaluations.
- **Information, not luck.** An observation with pass probability `p` carries `-log2(p)` bits. A candidate survives by chance with probability `2^-bits`. The search space has `2^N` candidates, so you need clearly more than `N` bits. Typical values: mossy at 10 %: 3.3 bits, plain at 10 %: 0.15 bits; a mossy-or-plain cobblestone block averages about 0.47 bits (0.88 for the 70 % pieces). Searching ±100,000 blocks at every block over 41 heights is about 41 bits; with `grid=16` it is far smaller. The [candidate chart in the README](../README.md#options) shows it on a real example: 16 blocks leave 23,408 candidates in a ±20,000-block search, 32 leave 487, and from 48 on only the true position is left.
- **Tolerance.** `k=N` accepts candidates with up to `N` wrong observations, in case you misread blocks. It costs bits: every tolerated error lets more false candidates through, so you need more observations.

## Why it is fast

1. **Only chunk corners.** Structure origins (village meeting points, ancient-city centres) sit on a fixed spot of a chunk, so `grid=16` tests one candidate per 16 × 16 blocks instead of 256: **256 times fewer positions**.
2. **Only legal chunks.** Structures are placed per region of `S` chunks and may only start in the first `L` of them (`spacing=S:L`; villages 34:26, ancient cities 24:16). The finder walks only allowed chunk indices: another factor of 1.7 (villages) to 2.25 (ancient cities).
3. **Spawn first.** Tiles are searched in square rings around 0,0, because players build near spawn. A good hit usually shows up in the first minutes.
4. **A cheap hash.** `U` is about a dozen 64-bit integer operations. On the CPU the 48-bit multiply is split into 24-bit halves, so it fits in 64-bit lanes without overflow, and 8 candidates are hashed per vector instruction (AVX-512, or AVX2 in two halves). The first two observations are tested for all 8 lanes at once; only survivors are checked one by one.
5. **GPU.** `gpufinder.cs` compiles an OpenCL kernel at runtime through `OpenCL.dll` (no SDK). One work item walks `RUN` consecutive candidates in a small state machine, one hash per loop iteration, and moves on as soon as a candidate fails. Observations live in `__constant` memory, hits are collected with an atomic counter. The best `RUN` was measured per vendor (64 on NVIDIA, 128 or more on AMD). The work is cut into tiles of about 2 × 10^9 candidates so a single dispatch stays below the Windows GPU watchdog. On a laptop it picks the NVIDIA/AMD card over the Intel iGPU.

Measured rates are in the [README](../README.md#speed).

## What was checked

All against worlds generated by the real game (vanilla 26.3 server, random seeds, structure pieces and blocks read from the save files, `U` from `examples/u.py`):

- **The roll itself.** Three fresh worlds; the per-structure numbers are in the [README](../README.md#where-it-works). Villages, ruined portals, ancient cities, bastions and trail ruins agree (one contradiction in 954 gravel blocks); trial-chamber copper bulbs have 9 contradictions in 168 that are not explained yet.
- **The finders.** CPU and GPU finder both report the true origin for all three example sets, including a rotated village (`rot=1`, `rot=3`) and an ancient city whose origin sits at a rotated chunk offset (`rot=1`). The independent Python implementation in `examples/u.py` agrees with every observation of every example.
- **Uniqueness.** `village_a` (124 blocks, 82 bits): one candidate in ±3,000,000 blocks. `ancient_wall` (48 bricks, 45.5 bits) over the whole world (±30,000,000, about 2^44.5 positions): the true position plus one false candidate, which is what 45.5 bits against 44.5 bits of space predicts.

## Reference implementation and self-check

[`examples/u.py`](../examples/u.py) is `U` in 20 lines of Python:

```sh
python examples/u.py 100 70 -250     # U(100, 70, -250) = 0.517350
```

[`examples/check.py`](../examples/check.py) checks, for each of the three example sets, that every observation matches `U` at the known origin, and with a finder path as argument also that the finder reports that origin:

```sh
python examples/check.py             # Python only
python examples/check.py ./cpufinder
```

The three example sets (`village_a`, `village_b`, `ancient_wall`) were read from the save files of freshly generated worlds; the true origin of each is in `examples/cases.json`.

## What would fix it

The processors seed their random source with the position only. Mixing the world seed into that source (the way feature decoration does) would make the aged blocks differ per world, and this whole technique would stop working.
