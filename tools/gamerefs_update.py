#!/usr/bin/env python3
"""Keeps the reference assemblies CI builds against in step with the game on Steam.

    python tools/gamerefs_update.py check APPINFO
        Reads the output of `steamcmd +login anonymous +app_info_print 3241660` and compares the public Steam build
        with the tag pinned in tools/gamerefs/gamerefs.lock. Prints build=, pinned= and outdated= lines (the
        format of $GITHUB_OUTPUT). The scheduled workflow .github/workflows/game-update.yml uses it.

    python tools/gamerefs_update.py refresh --game-version v0.5.4 --store ../gamerefs [--game-dir DIR]
        On a maintainer PC with the game installed and updated:
        1. makes new reference assemblies with tools/gamerefs;
        2. commits them to the clone of the private store (--store; cloned if missing), tags b<Steam build> and
           pushes;
        3. opens a pull request in this repository that changes only gamerefs.lock.
        --dry-run stops after step 1 and shows which assemblies changed. --no-pr commits the pin on a local branch
        and pushes nothing in this repository.

Run from the repository root.
"""
import argparse
import os
import pathlib
import re
import shutil
import subprocess
import sys
import tempfile

APP_ID = "3241660"
LOCK = pathlib.Path("tools/gamerefs/gamerefs.lock")
STORE_REPO = "haulnet/gamerefs"
DEFAULT_GAME_DIR = r"C:\Program Files (x86)\Steam\steamapps\common\REPO"
# What tools/gamerefs writes besides GAMEREFS.txt; replaced as a whole so an assembly the mod no longer references
# does not stay behind in the store.
GENERATED_DIRS = ("BepInEx", "REPO_Data")


class Failure(Exception):
    pass


# ---- Steam data ---------------------------------------------------------------------------------------------------

def parse_vdf(text):
    """Steam's KeyValues text format: quoted keys, quoted values or nested { } blocks. Returns nested dicts."""
    tokens = re.findall(r'"((?:[^"\\]|\\.)*)"|([{}])', text)
    root, stack, key = {}, [], None
    current = root
    for quoted, brace in tokens:
        if brace == "{":
            if key is None:
                raise ValueError("a block without a key")
            child = {}
            current[key] = child
            stack.append(current)
            current, key = child, None
        elif brace == "}":
            if not stack:
                raise ValueError("an unmatched }")
            current, key = stack.pop(), None
        elif key is None:
            key = quoted
        else:
            current[key] = quoted
            key = None
    if stack:
        raise ValueError("an unclosed block")
    return root


def public_build_id(appinfo_text):
    """The build of the public branch in `app_info_print` output (SteamCMD prints its own lines around it)."""
    start = appinfo_text.find(f'"{APP_ID}"\n')
    if start < 0:
        start = appinfo_text.find(f'"{APP_ID}"\r\n')
    if start < 0:
        raise ValueError(f"no app info for {APP_ID} in the SteamCMD output")
    data = parse_vdf(appinfo_text[start:])
    try:
        build = data[APP_ID]["depots"]["branches"]["public"]["buildid"]
    except KeyError:
        raise ValueError("the app info has no depots/branches/public/buildid") from None
    if not build.isdigit():
        raise ValueError(f"build id {build!r} is not a number")
    return build


def installed_build_id(game_dir):
    """The build Steam installed, from its manifest two folders above the game folder (as tools/gamerefs reads it)."""
    manifest = pathlib.Path(game_dir).resolve().parent.parent / f"appmanifest_{APP_ID}.acf"
    if not manifest.is_file():
        raise Failure(f"{manifest} not found: is the game installed through Steam in {game_dir}?")
    match = re.search(r'"buildid"\s+"(\d+)"', manifest.read_text(encoding="utf-8", errors="replace"))
    if not match:
        raise Failure(f"{manifest} names no build")
    return match.group(1)


# ---- The pin ------------------------------------------------------------------------------------------------------

def pinned_tag(lock_text):
    match = re.search(r"^GAMEREFS_TAG=(\S+)$", lock_text, re.MULTILINE)
    if not match:
        raise ValueError(f"{LOCK} has no GAMEREFS_TAG line")
    return match.group(1)


def with_pin(lock_text, tag):
    return re.sub(r"^GAMEREFS_TAG=\S+$", f"GAMEREFS_TAG={tag}", lock_text, count=1, flags=re.MULTILINE)


def tag_for(build):
    return f"b{build}"


def check_game_version(text):
    if not re.fullmatch(r"v\d+\.\d+\.\d+[0-9A-Za-z.+-]*", text):
        raise Failure(f"--game-version {text!r}: give the version the main menu shows, for example v0.5.4")
    return text


def store_remote_kind(url):
    """'github' for the private store on GitHub, 'local' for a folder (tests), None for anything else."""
    if re.fullmatch(r"(?:git@github\.com:|https://github\.com/|ssh://git@github\.com/)"
                    + re.escape(STORE_REPO) + r"(?:\.git)?/?", url):
        return "github"
    if "://" not in url and not re.match(r"^[\w.-]+@[\w.-]+:", url):
        return "local"
    return None


# ---- Commands -----------------------------------------------------------------------------------------------------

def command_check(args):
    text = pathlib.Path(args.appinfo).read_text(encoding="utf-8", errors="replace")
    build = public_build_id(text)
    pinned = pinned_tag(LOCK.read_text(encoding="utf-8"))
    print(f"build={build}")
    print(f"pinned={pinned}")
    print(f"outdated={'true' if tag_for(build) != pinned else 'false'}")
    return 0


def run(command, cwd=None, capture=False):
    print("+ " + " ".join(str(c) for c in command), file=sys.stderr)
    result = subprocess.run([str(c) for c in command], cwd=cwd, text=True,
                            stdout=subprocess.PIPE if capture else None)
    if result.returncode != 0:
        raise Failure(f"{command[0]} {command[1] if len(command) > 1 else ''} failed ({result.returncode})")
    return (result.stdout or "").strip() if capture else ""


def git(repo, *args, capture=True):
    return run(["git", "-C", repo, *args], capture=capture)


def require_clean(repo, what):
    if git(repo, "status", "--porcelain", "--untracked-files=no"):
        raise Failure(f"{what} ({repo}) has uncommitted changes")


def prepare_store(store):
    if not store.exists():
        run(["gh", "repo", "clone", STORE_REPO, store])
    url = git(store, "remote", "get-url", "origin")
    kind = store_remote_kind(url)
    if kind is None:
        raise Failure(f"{store}: origin is {url}; the reference assemblies go only to {STORE_REPO}")
    if kind == "github":
        visibility = run(["gh", "repo", "view", STORE_REPO, "--json", "visibility", "-q", ".visibility"], capture=True)
        if visibility != "PRIVATE":
            raise Failure(f"{STORE_REPO} is {visibility or 'not readable'}, not PRIVATE: nothing is pushed")
    require_clean(store, "the store clone")
    git(store, "fetch", "--tags", "origin", capture=False)
    git(store, "checkout", "-q", "main", capture=False)
    git(store, "merge", "--ff-only", "-q", "origin/main", capture=False)


def generate(dotnet, game_dir, game_version, out):
    run([dotnet, "run", "--project", "tools/gamerefs", "-c", "Release", "--", game_dir, out,
         "--game-version", game_version])


def changed_assemblies(store, pinned, out):
    """Assemblies whose reference copy differs from the pinned tag (empty: the game's code did not change)."""
    changed = []
    for path in sorted(p for p in out.rglob("*.dll")):
        relative = path.relative_to(out).as_posix()
        try:
            old = subprocess.run(["git", "-C", str(store), "show", f"{pinned}:{relative}"],
                                 stdout=subprocess.PIPE, check=True).stdout
        except subprocess.CalledProcessError:
            old = None
        if old != path.read_bytes():
            changed.append(relative)
    return changed


def publish_store(store, out, tag, message):
    for name in GENERATED_DIRS:
        shutil.rmtree(store / name, ignore_errors=True)
    for item in out.iterdir():
        target = store / item.name
        if item.is_dir():
            shutil.copytree(item, target)
        else:
            shutil.copy2(item, target)
    git(store, "add", "-A", capture=False)
    git(store, "commit", "-q", "-m", message, capture=False)
    git(store, "tag", "-a", tag, "-m", message, capture=False)
    git(store, "push", "-q", "origin", "HEAD:main", tag, capture=False)


def open_pin_pr(tag, game_version, build, changed, no_pr):
    repo = "."
    require_clean(repo, "this repository")
    start = git(repo, "rev-parse", "--abbrev-ref", "HEAD")
    branch = f"build/gamerefs-{game_version}-{tag}"
    git(repo, "fetch", "-q", "origin", "main", capture=False)
    git(repo, "switch", "-q", "-c", branch, "origin/main", capture=False)
    try:
        LOCK.write_text(with_pin(LOCK.read_text(encoding="utf-8"), tag), encoding="utf-8", newline="\n")
        title = f"build: refresh R.E.P.O. {game_version} reference assemblies"
        git(repo, "commit", "-q", "-m", title, "--", str(LOCK), capture=False)
        if no_pr:
            print(f"Committed the pin on local branch {branch}; nothing pushed.")
            return
        code = (f"Reference assemblies that changed: {', '.join(changed)}."
                if changed else "The game's code did not change: every reference assembly is the same as before, "
                                "only GAMEREFS.txt (game version, build) differs.")
        body = (f"Points CI and releases at the reference assemblies for R.E.P.O. {game_version} "
                f"(Steam build {build}), tag `{tag}` of the private store. Made by `tools/gamerefs_update.py`.\n\n"
                f"{code}\n\nCI of this pull request is the compile check against the new game.")
        git(repo, "push", "-q", "-u", "origin", branch, capture=False)
        run(["gh", "pr", "create", "--title", title, "--body", body])
    finally:
        git(repo, "switch", "-q", start, capture=False)


def command_refresh(args):
    game_version = check_game_version(args.game_version)
    game_dir = pathlib.Path(args.game_dir)
    build = installed_build_id(game_dir)
    tag = tag_for(build)
    pinned = pinned_tag(LOCK.read_text(encoding="utf-8"))
    if tag == pinned and not args.dry_run:
        print(f"Already pinned: {pinned} is the installed build. Nothing to do.")
        return 0
    store = pathlib.Path(args.store).resolve()
    prepare_store(store)
    if not args.dry_run and tag in git(store, "tag", "--list", tag).split():
        raise Failure(f"the store already has tag {tag}: change gamerefs.lock to it by hand")
    out = pathlib.Path(tempfile.mkdtemp(prefix="gamerefs-")) / "out"
    try:
        generate(args.dotnet, game_dir, game_version, out)
        changed = changed_assemblies(store, pinned, out)
        print(f"Installed build {build} ({game_version}); pinned {pinned}.")
        print("Changed reference assemblies: " + (", ".join(changed) if changed else
                                                   "none (the game's code did not change)"))
        if args.dry_run:
            print("Dry run: nothing committed or pushed.")
            return 0
        publish_store(store, out, tag, f"R.E.P.O. {game_version}, Steam build {build}")
        print(f"Pushed {tag} to the store.")
        open_pin_pr(tag, game_version, build, changed, args.no_pr)
    finally:
        shutil.rmtree(out.parent, ignore_errors=True)
    return 0


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    commands = parser.add_subparsers(dest="command", required=True)
    check = commands.add_parser("check", help="compare the public Steam build with the pin")
    check.add_argument("appinfo", help="file with the output of steamcmd +app_info_print 3241660")
    refresh = commands.add_parser("refresh", help="make, store and pin reference assemblies for the installed game")
    refresh.add_argument("--game-version", required=True, help="the version the main menu shows, e.g. v0.5.4")
    refresh.add_argument("--store", required=True, help=f"clone of {STORE_REPO} (cloned there if missing)")
    refresh.add_argument("--game-dir", default=DEFAULT_GAME_DIR)
    refresh.add_argument("--dotnet", default=os.environ.get("DOTNET", "dotnet"))
    refresh.add_argument("--dry-run", action="store_true", help="make and compare only; commit and push nothing")
    refresh.add_argument("--no-pr", action="store_true", help="commit the pin on a local branch; push no branch")
    args = parser.parse_args(argv)
    try:
        return command_check(args) if args.command == "check" else command_refresh(args)
    except (Failure, ValueError, OSError) as error:
        print(f"gamerefs_update: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
