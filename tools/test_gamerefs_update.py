"""Checks of tools/gamerefs_update.py. Run from the repository root: python -m unittest discover -s tools"""
import pathlib
import tempfile
import unittest

import gamerefs_update as g

# Shaped like `steamcmd +login anonymous +app_info_print 3241660`: SteamCMD's own lines, then the app's KeyValues.
APPINFO = """Redirecting stderr to '/home/runner/Steam/logs/stderr.txt'
Logging in using anonymous login ... OK
AppID : 3241660, change number : 31234567/0, last change : Thu Dec 17 2026
"3241660"
{
\t"common"
\t{
\t\t"name"\t\t"R.E.P.O."
\t\t"type"\t\t"Game"
\t}
\t"depots"
\t{
\t\t"3241661"
\t\t{
\t\t\t"manifests"
\t\t\t{
\t\t\t\t"public"
\t\t\t\t{
\t\t\t\t\t"gid"\t\t"1234"
\t\t\t\t}
\t\t\t}
\t\t}
\t\t"branches"
\t\t{
\t\t\t"public"
\t\t\t{
\t\t\t\t"buildid"\t\t"26893562"
\t\t\t\t"timeupdated"\t\t"1795602386"
\t\t\t}
\t\t\t"beta"
\t\t\t{
\t\t\t\t"buildid"\t\t"26900000"
\t\t\t\t"description"\t\t"beta \\"branch\\""
\t\t\t}
\t\t}
\t}
}
Unloading Steam API...OK
"""


class SteamData(unittest.TestCase):
    def test_public_build_not_beta(self):
        self.assertEqual(g.public_build_id(APPINFO), "26893562")

    def test_windows_line_ends(self):
        self.assertEqual(g.public_build_id(APPINFO.replace("\n", "\r\n")), "26893562")

    def test_no_app_info(self):
        with self.assertRaises(ValueError):
            g.public_build_id("Logging in using anonymous login ... FAILED\n")

    def test_no_public_branch(self):
        with self.assertRaises(ValueError):
            g.public_build_id(APPINFO.replace('"public"\n\t\t\t{\n\t\t\t\t"buildid"', '"other"\n\t\t\t{\n\t\t\t\t"buildid"'))

    def test_unclosed_block(self):
        with self.assertRaises(ValueError):
            g.parse_vdf('"a"\n{\n"b" "c"\n')

    def test_installed_build_from_manifest(self):
        with tempfile.TemporaryDirectory() as root:
            steamapps = pathlib.Path(root, "steamapps")
            game = steamapps / "common" / "REPO"
            game.mkdir(parents=True)
            (steamapps / "appmanifest_3241660.acf").write_text('"AppState"\n{\n\t"buildid"\t\t"26893562"\n}\n')
            self.assertEqual(g.installed_build_id(game), "26893562")

    def test_installed_build_without_manifest(self):
        with tempfile.TemporaryDirectory() as root:
            with self.assertRaises(g.Failure):
                g.installed_build_id(pathlib.Path(root, "a", "b"))


class Pin(unittest.TestCase):
    LOCK = "# comment GAMEREFS_TAG=x\nGAMEREFS_TAG=b26813769\n"

    def test_reads_the_line_not_the_comment(self):
        self.assertEqual(g.pinned_tag(self.LOCK), "b26813769")

    def test_changes_only_the_tag(self):
        self.assertEqual(g.with_pin(self.LOCK, "b26893562"), "# comment GAMEREFS_TAG=x\nGAMEREFS_TAG=b26893562\n")

    def test_the_repository_lock_parses(self):
        tag = g.pinned_tag((pathlib.Path(__file__).resolve().parent / "gamerefs" / "gamerefs.lock").read_text())
        self.assertRegex(tag, r"^b\d+$")

    def test_game_version(self):
        self.assertEqual(g.check_game_version("v0.5.4"), "v0.5.4")
        for wrong in ("0.5.4", "v0.5", "latest", "v0.5.4 [MODDED]"):
            with self.assertRaises(g.Failure):
                g.check_game_version(wrong)


class StoreRemote(unittest.TestCase):
    def test_the_private_store(self):
        for url in ("git@github.com:haulnet/gamerefs.git", "https://github.com/haulnet/gamerefs",
                    "https://github.com/haulnet/gamerefs.git", "ssh://git@github.com/haulnet/gamerefs.git"):
            self.assertEqual(g.store_remote_kind(url), "github", url)

    def test_a_local_folder(self):
        self.assertEqual(g.store_remote_kind(r"C:\work\gamerefs-bare.git"), "local")
        self.assertEqual(g.store_remote_kind("/tmp/gamerefs.git"), "local")

    def test_anything_else_is_refused(self):
        for url in ("https://github.com/haulnet/haulnet-repo.git", "git@github.com:someone/gamerefs.git",
                    "https://gitlab.com/haulnet/gamerefs.git", "git@example.org:haulnet/gamerefs.git",
                    "https://github.com/haulnet/gamerefs-public"):
            self.assertIsNone(g.store_remote_kind(url), url)


if __name__ == "__main__":
    unittest.main()
