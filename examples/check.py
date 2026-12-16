"""Self-check for the examples.

  python check.py                  checks every observation against u.py at the known origin (no finder needed)
  python check.py ../cpufinder     also runs the finder on a small area around the origin and expects that hit

Exit code 0 = everything agreed."""
import json, subprocess, sys
from pathlib import Path
from u import u, rotate

here = Path(__file__).parent
cases = json.loads((here / "cases.json").read_text())
exe = sys.argv[1] if len(sys.argv) > 1 else None
bad = 0
for name, c in cases.items():
    obs = [(int(t[0]), int(t[1]), int(t[2]), t[3]) for t in (l.split() for l in (here / f"{name}.txt").read_text().splitlines()) if len(t) == 4]
    ox, oy, oz = c["truth"]
    wrong = 0
    for dx, dy, dz, kind in obs:
        rx, rz = rotate(dx, dz, c["rot"])
        aged = u(ox + rx, oy + dy, oz + rz) < float(kind[3:])
        wrong += aged != kind.startswith("lt:")
    print(f"{name}: {len(obs) - wrong}/{len(obs)} observations agree with U at the true origin {tuple(c['truth'])}")
    bad += wrong
    if exe:
        args = [exe, f"obs={here / (name + '.txt')}", f"r={c['demo_r']}", f"y={c['y']}", f"grid={c['grid']}",
                f"phase={c['phase']}", f"spacing={c['spacing']}"]
        out = subprocess.run(args, capture_output=True, text=True).stdout
        want = f"HIT x={ox} y={oy} z={oz} rot={c['rot']} wrong=0"
        ok = want in out
        print(f"   finder: {'found the origin' if ok else 'DID NOT find the origin'} | {out.strip().splitlines()[-1]}")
        bad += not ok
print("OK" if not bad else "FAILED")
sys.exit(bool(bad))
