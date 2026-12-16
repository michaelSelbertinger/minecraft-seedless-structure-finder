# minecraft-seedless-structure-finder

**Find where a Minecraft structure stands from a few aged blocks, without knowing the world seed.**

When the game builds villages, ruined portals, ancient cities, bastions or trail ruins from templates, post-processing rules age some of the blocks: cobblestone becomes mossy, obsidian becomes crying obsidian, deepslate bricks become cracked. Each rule rolls a random number, and the game seeds that roll **with the block's coordinates only**. The result is a fixed value `U(x, y, z)` for every position, identical in every world. Which blocks end up aged is therefore a function of where the structure stands.

Read it backwards: given which blocks of a building are aged and which are not, only a few positions can produce that pattern. This repo searches for them.

![Reading one wall: five blocks of a village house, their coordinates, their U value and whether the game made them mossy](docs/img/reading-one-wall.png)

<sub>Screenshot of a village house in a throwaway vanilla 26.3 world. Every `U` is computed from the coordinates with [`examples/u.py`](examples/u.py); the game's choice of mossy or plain matches all five.</sub>

## The roll

Structure templates are placed through *processors*. A processor that ages blocks creates its random source from the block position and nothing else:

```java
// Mth.getSeed(x, y, z)
long l = (long)(x * 3129871) ^ (long)z * 116129781L ^ (long)y;   // x * 3129871 overflows as an int
l = l * l * 42317861L + l * 11L;
long seed = l >> 16;

// processor: one LegacyRandomSource per block, then the rule
if (RandomSource.create(seed).nextFloat() < p) { /* age the block */ }
```

`RandomSource` is Java's 48-bit linear congruential generator, so the first `nextFloat()` is a single step:

```text
s = (seed ^ 0x5DEECE66D) & (2^48 - 1)
s = (s * 0x5DEECE66D + 0xB) & (2^48 - 1)
U(x, y, z) = (s >> 24) / 2^24
```

The finder does not reverse the hash. It evaluates `U` at `origin + offset` for every candidate origin and drops the candidate at the first observation that disagrees (`lt:p` needs `U < p`, `ge:p` needs `U >= p`). That is about a dozen integer operations per test.

## How much one block tells you

A rule with probability `p` gives `-log2(p)` bits if the block is aged and `-log2(1-p)` bits if it is not. The finder prints the sum of your observations.

| `p` | Used by | Aged block | Unaged block | Average per block |
|---|---|---|---|---|
| 0.1 | mossy cobblestone, packed mud, copper bulbs | 3.32 bits | 0.15 bits | 0.47 bits |
| 0.15 | crying obsidian | 2.74 bits | 0.23 bits | 0.61 bits |
| 0.2 | mossy cobblestone (some pieces), trail-ruin dirt | 2.32 bits | 0.32 bits | 0.72 bits |
| 0.3 | cracked deepslate, cracked blackstone, village carrots | 1.74 bits | 0.51 bits | 0.88 bits |
| 0.5 | | 1.00 bit | 1.00 bit | 1.00 bit |
| 0.7 | mossy cobblestone (some pieces) | 0.51 bits | 1.74 bits | 0.88 bits |

To get a single answer you need more bits than the search space has, `log2(number of candidates)`:

| Search radius | Village (`grid=16`, 56 heights) | Ancient city (`grid=16`, 1 height) | Any block (`grid=1`, 128 heights) |
|---|---|---|---|
| ±20,000 | 29.6 bits | 23.4 bits | 39.6 bits |
| ±300,000 | 37.4 bits | 31.2 bits | 47.4 bits |
| ±3,000,000 | 44.1 bits | 37.9 bits | 54.0 bits |
| whole world, ±30,000,000 | 50.7 bits | 44.5 bits | 60.7 bits |

All with 4 rotations. Example: a village anywhere within ±3,000,000 needs 44 bits, which is 14 mossy blocks, or about 94 cobblestone blocks of average luck.

## Where it works

Checked against freshly generated vanilla 26.3 worlds: structure pieces and blocks read from the save files, `U` computed from the coordinates. A *contradiction* is a block that is still unaged although `U < p`.

| Structure | What you read | `p` | Unaged blocks checked | Contradictions |
|---|---|---|---|---|
| Village, plains | mossy cobblestone | 0.1 (0.2 / 0.7 on some pieces) | 1,730 | 0 |
| Village, taiga | mossy cobblestone | 0.1 | 1,018 | 0 |
| Village farms (plains) | wheat or carrots | 0.3 | 32 | 0 |
| Ruined portal | crying obsidian | 0.15 | 90 | 0 |
| Ancient city | cracked deepslate bricks / tiles | 0.3 | 13,625 | 0 |
| Bastion remnant | cracked polished blackstone bricks | 0.3 / 0.4 | 8,292 | 0 |
| Trail ruins | dirt in gravel | 0.2 | 954 | 1 |
| Trail ruins | packed mud in mud bricks | 0.1 | 519 | 0 |
| Trial chambers | oxidized copper bulbs | 0.1 | 168 | 9 (not clean yet, cause unknown) |

Some templates contain aged blocks to begin with (a cracked brick that is cracked whatever `U` says), so an aged block is weaker evidence than the table above suggests in those places; take the template as your reference.

**Not usable:** structures built by code with the world-seeded decoration random (dungeons, mineshafts, strongholds, nether fortresses, desert and jungle temples, ocean monuments), and village street paths, where natural grass makes the reading too noisy.

## What is in here

| Path | What |
|---|---|
| [`src/cpufinder.c`](src/cpufinder.c) | The finder on the CPU. One C file, no dependencies, AVX-512 / AVX2 vectorised, multi-threaded. Tested on Windows; the Linux/macOS path (pthreads) compiles but has not been run by us. x86-64 only. |
| [`src/gpufinder.cs`](src/gpufinder.cs) | The same search as an OpenCL kernel, about 20x faster than a desktop CPU. One C# file, built with the compiler that ships with Windows. |
| [`examples/`](examples) | Three observation sets read from freshly generated worlds, with known answers, a reference implementation of `U` in Python, and a self-check. |
| [`docs/how-it-works.md`](docs/how-it-works.md) | The full explanation: the formula, the rules, the search and the speed tricks. |

## Quick start

**Build the CPU finder** (needs clang or gcc; [Zig](https://ziglang.org/) works too and is a single download):

```sh
zig cc -O3 -march=native src/cpufinder.c -o cpufinder          # Windows: -o cpufinder.exe
clang -O3 -march=native src/cpufinder.c -o cpufinder -lm -lpthread   # Linux / macOS with clang or gcc
```

`-march=native` matters: without AVX2 / AVX-512 the vector code still runs, but several times slower.

**Try an example** (124 blocks of two village houses, area ±1000 blocks):

```sh
./cpufinder obs=examples/village_a.txt r=1000 y=55:110 phase=0,0 spacing=34:26
```

```text
CPU, 12 threads | 124 observations, 82.2 bits | area +-1000 blocks, grid 16, 56 heights, 4 rotation(s): 2.08e+06 positions (2^21.0)
HIT x=-416 y=63 z=-272 rot=1 wrong=0 after 0.0s
searched in 0.0s: 2.195e+06 positions, 1.234e+09/s, 1 candidate(s)
```

**Check that everything agrees** (the first part needs only Python):

```sh
python examples/check.py ./cpufinder
```

```text
village_a: 124/124 observations agree with U at the true origin (-416, 63, -272)
   finder: found the origin | searched in 0.0s: 2.195e+06 positions, 9.435e+08/s, 1 candidate(s)
...
OK
```

**Search for something yourself:**

```sh
./cpufinder obs=my_blocks.txt r=100000 y=55:110 spacing=34:26
```

**GPU version** (Windows, any OpenCL driver):

```bat
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe -optimize+ -platform:x64 -out:gpufinder.exe src\gpufinder.cs
gpufinder.exe obs=examples\village_a.txt r=3000000 y=55:110 phase=0,0 spacing=34:26
```

## Observation file

One block per line, as an offset from the structure's **start origin**, plus what you saw:

```text
# dx dy dz  kind
-46 10 -8 lt:0.1      this block is aged     (mossy cobblestone, aged if U < 0.1)
-47 10 -9 ge:0.1      this block is not aged (plain cobblestone, U >= 0.1)
```

- `lt:P` means aged (`U < P`), `ge:P` means not aged (`U >= P`). `P` is the aging probability of the processor that built that piece.
- Offsets are in the structure's template orientation. The finder tries all four rotations itself.
- Lines that do not parse (such as `#` comments) are skipped, and text after the fourth column is ignored.
- Examples: [`village_a.txt`](examples/village_a.txt), [`ancient_wall.txt`](examples/ancient_wall.txt). They were read from the save files of fresh worlds, not from pictures, so they contain no reading mistakes.

### Finder parameters per structure

| Structure | `spacing` | `grid` / `phase` / `y` |
|---|---|---|
| Village | `34:26` | `16`, `0,0`, `55:110` |
| Ancient city | `24:16` | `16`, `-13,-20`, `-52:-52` |
| Anything else (ruined portal, bastion, trail ruins, ...) | none | `grid=1`, any reference block |

- A village's origin is its first piece (the meeting point), which always sits on a chunk corner. Ancient cities start at y = -52, with the origin at a fixed offset from the chunk corner (that is what `phase=-13,-20` encodes).
- `grid=16` only tests chunk corners, 256 times fewer positions than `grid=1`. `grid=1` works with any reference block, it is just much slower.
- The finders have been run end to end on villages and ancient cities only.

## Options

```text
cpufinder obs=FILE r=BLOCKS y=Y0:Y1 [rot=0123] [grid=16] [phase=x,z] [spacing=34:26] [k=0] [maxs=0] [threads=0]
```

| Option | Meaning |
|---|---|
| `obs` | observation file |
| `r` | search radius in blocks around 0,0 (the world border is 30,000,000) |
| `y` | height range of the origin, `low:high` |
| `rot` | rotations to try, a subset of `0123` |
| `grid` | candidates only on a multiple of this many blocks (16 = chunk corners, 1 = everywhere) |
| `phase` | where the origin sits inside its chunk for rotation 0 |
| `spacing` | `S:L`: structures only start in the first `L` chunks of every `S`-chunk region |
| `k` | tolerate this many misread blocks (slower, and needs more observations to stay unique) |
| `maxs` | stop after this many seconds |
| `threads` | CPU threads (default: all). The GPU version has `run=N` instead, see the source. |

The search spirals outwards from 0,0, because that is where people build, so a hit near spawn shows up early. The program prints the information content of your observations (`82.2 bits`) next to the size of the search space (`2^21.0`). **Your bits need to exceed the space, or you get many false candidates.**

![Candidates left after 0, 1, 2 ... 124 observed blocks: from 819 million down to the single true position](docs/img/candidates-per-block.png)

<sub>Measured with `cpufinder` on the `village_a` example (blocks taken in a fixed random order); the grey bars are the expected values where the candidate list is too long to count.</sub>

## Speed

Rough figures, rounded, from consumer hardware:

| Hardware | Positions / s |
|---|---|
| GPU, laptop or mid-range desktop (`gpufinder`) | about 5 to 7 × 10^10 |
| Desktop CPU with AVX-512 (`cpufinder`) | about 3 × 10^9 |
| Laptop CPU with AVX2 (`cpufinder`) | about 10^9 |

What that buys:

- `village_a` (82 bits), ±3,000,000 blocks, 56 heights, 4 rotations: exactly one candidate, the true one, in 295 s on the GPU. The same ±300,000 search takes 63 s on the CPU.
- `ancient_wall` (48 bricks, 45.5 bits), **the whole world** (±30,000,000): 2 candidates, one is the truth, in 535 s on the GPU. The area is about 2^44.5 positions, so a bit more than one false candidate is the expected result.

## Limits, honestly

- **You have to read the blocks yourself.** The tool takes observations and returns coordinates. Mapping what you see in a screenshot onto the building's template coordinates is manual work (the templates are in the game's jar), and a wrong reading costs bits. `k=` tolerates a few.
- **Only the first roll.** One block, aged or not, `lt:` / `ge:`. In a farm that means carrot-or-not; potatoes and beetroots come from later rolls, and villagers replant their fields anyway.
- **Aged blocks must still be there.** Players can replace or break blocks. Mossy stone that someone mined proves nothing.
- **Verified on 26.3 only in this repo.** The checks below ran on freshly generated 26.3 worlds. The same code path exists in older versions, but nothing here tests them.
- The CPU build is x86-64 only (it uses 512-bit vector types; other CPUs would need a port).

## Self-check

`python examples/check.py ./cpufinder` confirms that every observation of the three example sets matches `U` at the known origin, and that the finder reports that origin. Details of what was measured are in [docs/how-it-works.md](docs/how-it-works.md#what-was-checked).

## Responsible use

This can narrow down where a base or a recorded clip is located. Use it on your own worlds, on seeds and footage you have permission to analyse, and for research, not to find or harass people.

The fix belongs to Mojang: mixing the world seed into the structure processors' random source would make the aged blocks differ per world.

## License

[MIT](LICENSE). Not affiliated with or endorsed by Mojang or Microsoft. Minecraft is a trademark of Mojang Synergies AB.
