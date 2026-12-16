"""Reference implementation of the per-position roll U(x, y, z) (pure Python, slow, for checking)."""
M64, M48, MUL = (1 << 64) - 1, (1 << 48) - 1, 0x5DEECE66D


def u(x, y, z):
    """First nextFloat() of RandomSource.create(Mth.getSeed(x, y, z)): a float in [0, 1), same in every world."""
    x32 = (x * 3129871) & 0xFFFFFFFF                      # Java int overflow
    if x32 >> 31:
        x32 -= 1 << 32
    l = (x32 ^ (z * 116129781) ^ y) & M64                 # Mth.getSeed
    l = (l * (l * 42317861 + 11)) & M64
    seed = (l - (1 << 64) if l >> 63 else l) >> 16        # arithmetic shift, like Java's >>
    s = ((seed & M64) ^ MUL) & M48                        # LegacyRandomSource.setSeed
    s = (s * MUL + 0xB) & M48                             # next(24): one LCG step ...
    return (s >> 24) / (1 << 24)                          # ... top 24 bits


def rotate(dx, dz, times):
    """Structure rotation: (dx, dz) -> (-dz, dx), `times` times."""
    for _ in range(times):
        dx, dz = -dz, dx
    return dx, dz


if __name__ == "__main__":
    import sys
    x, y, z = map(int, sys.argv[1:4])
    print(f"U({x}, {y}, {z}) = {u(x, y, z):.6f}")
