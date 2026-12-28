"""Offline checks for publishing and verifying shared libmpv sources."""
import hashlib
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

import libmpv_source as core


SOURCE_VERSION = core.SOURCE_TAG.removeprefix("v")
series, patch_number = SOURCE_VERSION.rsplit(".", 1)
LATER_VERSION = f"{series}.{int(patch_number) + 1}"
ASSET = {"name": core.ARCHIVE, "state": "uploaded", "digest": f"sha256:{core.SHA256}",
         "browser_download_url": core.URL}
RELEASE = {"tag_name": core.SOURCE_TAG, "draft": False, "assets": [ASSET]}


@patch.object(core, "fetch_release")
class UploadTests(unittest.TestCase):
    def test_offline_skips_lookup(self, fetch):
        self.assertFalse(core.needs_upload(SOURCE_VERSION, offline=True))
        fetch.assert_not_called()

    def test_only_first_publication_uploads_source(self, fetch):
        fetch.return_value = None
        self.assertTrue(core.needs_upload(SOURCE_VERSION, offline=False))
        with self.assertRaises(ValueError):
            core.needs_upload(LATER_VERSION, offline=False)

    def test_reuse_uploaded_asset(self, fetch):
        fetch.return_value = RELEASE
        for version in (SOURCE_VERSION, LATER_VERSION):
            self.assertFalse(core.needs_upload(version, offline=False))

    def test_reject_invalid_release(self, fetch):
        for changes in ({"draft": True}, {"assets": []}, {"assets": [ASSET, ASSET]},
                        {"assets": [dict(ASSET, state="new")]},
                        {"assets": [dict(ASSET, browser_download_url=core.URL + ".other")]},
                        {"assets": [dict(ASSET, digest="sha256:" + "0" * 64)]}):
            fetch.return_value = RELEASE | changes
            with self.subTest(changes=changes), self.assertRaises(ValueError):
                core.needs_upload(SOURCE_VERSION, offline=False)

    def test_network_failure_does_not_trigger_upload(self, fetch):
        fetch.side_effect = OSError("connection failed")
        with self.assertRaises(OSError):
            core.needs_upload(SOURCE_VERSION, offline=False)


class ManifestTests(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.folder = Path(temp.name)
        self.manifest = self.folder / "SHA256SUMS.txt"

    def test_shared_source_requires_pinned_url_and_digest(self):
        url = f"# libmpv source: {core.URL}\n"
        digest = f"# SHA-256: {core.SHA256}\n"
        self.manifest.write_text(url + digest, encoding="ascii")
        for version in (SOURCE_VERSION, LATER_VERSION):
            core.verify_source(self.folder, version)
        for text in ("", url, digest, url.replace(core.SOURCE_TAG, "latest") + digest,
                     url + digest.replace(core.SHA256, "0" * 64)):
            self.manifest.write_text(text, encoding="ascii")
            with self.subTest(text=text), self.assertRaises(ValueError):
                core.verify_source(self.folder, LATER_VERSION)

    def test_local_archive_with_standard_checksum(self):
        archive = self.folder / core.ARCHIVE
        archive.write_bytes(b"test archive")
        with patch.object(core, "SHA256", hashlib.sha256(archive.read_bytes()).hexdigest()):
            self.manifest.write_text(f"{core.SHA256}  {core.ARCHIVE}\n", encoding="ascii")
            core.verify_source(self.folder, SOURCE_VERSION)
            with self.assertRaises(ValueError):
                core.verify_source(self.folder, LATER_VERSION)
            archive.write_bytes(b"changed")
            with self.assertRaises(ValueError):
                core.verify_source(self.folder, SOURCE_VERSION)


if __name__ == "__main__":
    unittest.main()
