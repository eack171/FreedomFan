"""
Builds Freedom Fan's changelog from git history, one entry per release (tags build-N).

  python .github/changelog.py N            -> JSON for the app (newest first), embedded in the exe
  python .github/changelog.py N --notes    -> Markdown notes for this build's GitHub release

The "HEAD" entry (commits since the last tag) is this build, number N.
"""
import json
import re
import subprocess
import sys

# Not worth listing, or (easter eggs) not meant to be announced.
SKIP = re.compile(r"^(Merge |Add files via upload|Update README\.md$|Fix Control name clash)|easter egg", re.I)


def git(*args):
    return subprocess.run(["git", *args], capture_output=True, text=True, encoding="utf-8").stdout


def main():
    sys.stdout.reconfigure(encoding="utf-8")   # Windows' console encoding can't print arrows etc.
    n = int(sys.argv[1])
    notes = "--notes" in sys.argv[2:]
    tags = sorted((t for t in git("tag", "--list", "build-*").split() if re.fullmatch(r"build-\d+", t)),
                  key=lambda t: int(t[6:]))
    tags = [t for t in tags if int(t[6:]) < n]

    entries, prev = [], None
    for ref in tags + ["HEAD"]:
        rng = f"{prev}..{ref}" if prev else ref
        lines = [l for l in git("log", rng, "--no-merges", "--pretty=%s\x1f%cs").splitlines() if l]
        changes = [l.split("\x1f")[0] for l in lines if not SKIP.match(l.split("\x1f")[0])]
        date = lines[0].split("\x1f")[1] if lines else ""
        build = n if ref == "HEAD" else int(ref[6:])
        if prev is None and ref != "HEAD":
            changes = changes[:12]   # the very first release covers all early history: keep it short
        entries.append({"build": build, "date": date, "changes": changes})
        prev = ref

    entries.reverse()
    if notes:
        mine = entries[0]["changes"] if entries else []
        print("## What's new\n")
        print("\n".join(f"- {c}" for c in mine) if mine else "- Maintenance build")
        print("\nDownload **FreedomFan.exe** below, double-click it and accept the admin prompt. "
              "Already running Freedom Fan? Use **Settings → Update** or the update banner.")
    else:
        print(json.dumps(entries, ensure_ascii=False))


if __name__ == "__main__":
    main()
