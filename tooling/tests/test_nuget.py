import base64
import hashlib
import io
import json
from pathlib import Path
import socketserver
import tempfile
import threading
import unittest
from urllib.parse import urlparse
from urllib.request import Request, urlopen
import zipfile
import gzip
from unittest.mock import patch

from tooling.reftrace_audit.nuget import (AuditError, Cache, assemblies, implementation_assembly,
                                          release_commit, source_url, unpack, validate_hash)
from tooling.reftrace_audit.inspect import assembly_commit, collect_source, compare, run
from tooling.reftrace_audit.__main__ import inventory


def served(body: bytes) -> io.BytesIO:
    """A complete response body as urlopen returns it, with its Content-Length."""
    response = io.BytesIO(body)
    response.headers = {"Content-Length": str(len(body))}
    return response


class CutOffServer(socketserver.ThreadingTCPServer):
    """Answers each path with fixed raw HTTP bytes and closes the connection: 1000 bytes announced, 400 sent."""
    daemon_threads = True
    allow_reuse_address = True
    RESPONSES = {
        "/length": b"HTTP/1.1 200 OK\r\nContent-Length: 1000\r\nConnection: close\r\n\r\n" + b"x" * 400,
        "/length-complete": b"HTTP/1.1 200 OK\r\nContent-Length: 1000\r\nConnection: close\r\n\r\n" + b"x" * 1000,
        "/chunked": b"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n3e8\r\n" + b"x" * 400,
        "/neither": b"HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n" + b"x" * 400,
    }

    def __init__(self):
        self.requests: dict[str, int] = {}
        self.lock = threading.Lock()
        super().__init__(("127.0.0.1", 0), CutOffHandler)


class CutOffHandler(socketserver.StreamRequestHandler):
    def handle(self):
        path = self.rfile.readline().split()[1].decode()
        while self.rfile.readline() not in (b"\r\n", b""):
            pass
        with self.server.lock:
            self.server.requests[path] = self.server.requests.get(path, 0) + 1
        self.wfile.write(self.server.RESPONSES[path])


class EvidenceTests(unittest.TestCase):
    def test_inventory_preserves_each_restored_target_context(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "global.json").write_text("{}")
            path = root / "custom-restore/Example/assets.json"
            path.parent.mkdir(parents=True)
            path.write_text(json.dumps({"targets": {"net10.0": {}, "net11.0/linux-x64": {}}}))
            with patch("tooling.reftrace_audit.__main__.ref_json", return_value={
                    "packages": [{"id": "Example", "version": "1.0.0", "direct": True}]}):
                rows = inventory({"projects": [{"projectPath": str(root / "Example.csproj"), "assetsPath": str(path)}]}, ["ref"])
            self.assertEqual(1, len(rows))
            self.assertEqual(2, len(rows[0]["origins"]))
            self.assertTrue(rows[0]["direct"])
            self.assertTrue(any(origin.endswith("#net11.0/linux-x64") for origin in rows[0]["origins"]))

    def test_hash_accepts_exact_bytes_and_rejects_changed_payload(self):
        digest = base64.b64encode(hashlib.sha512(b"package").digest())
        validate_hash(b"package", digest)
        with self.assertRaises(AuditError):
            validate_hash(b"changed", digest)

    def test_archive_rejects_traversal_and_symlink_before_extracting(self):
        for name, mode in [("../escape", None), ("/escape", None), ("link", 0o120777)]:
            with self.subTest(name=name), tempfile.TemporaryDirectory() as directory:
                buffer = io.BytesIO()
                with zipfile.ZipFile(buffer, "w") as archive:
                    entry = zipfile.ZipInfo(name)
                    if mode is not None:
                        entry.external_attr = mode << 16
                    archive.writestr(entry, "data")
                with self.assertRaises(AuditError):
                    unpack(buffer.getvalue(), Path(directory))
                self.assertEqual([], list(Path(directory).iterdir()))

    def test_nuspec_identity_and_repository_are_preserved(self):
        buffer = io.BytesIO()
        with zipfile.ZipFile(buffer, "w") as archive:
            archive.writestr("Example.nuspec", '<package><metadata><id>Example</id><version>1.2.3</version>'
                '<license type="expression">MIT</license><repository type="git" url="https://github.com/a/b" '
                'commit="' + 'a' * 40 + '"/></metadata></package>')
        with tempfile.TemporaryDirectory() as directory:
            evidence = unpack(buffer.getvalue(), Path(directory))
            self.assertEqual("Example", evidence["id"])
            self.assertEqual("1.2.3", evidence["version"])
            self.assertEqual("MIT", evidence["license"])
            self.assertEqual("a" * 40, evidence["repository"]["commit"])

    def test_package_without_identity_is_rejected(self):
        buffer = io.BytesIO()
        with zipfile.ZipFile(buffer, "w") as archive:
            archive.writestr("Empty.nuspec", "<package><metadata/></package>")
        with tempfile.TemporaryDirectory() as directory:
            with self.assertRaisesRegex(AuditError, "ID and version"):
                unpack(buffer.getvalue(), Path(directory))

    def test_framework_selection_prefers_contract_then_newest_supported_lib(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for relative in ["ref/net8.0/A.dll", "lib/net11.0/A.dll", "lib/net11.0/B.dll",
                             "lib/net8.0/B.dll", "runtimes/win-x64/native/C.dll"]:
                p = root / relative
                p.parent.mkdir(parents=True, exist_ok=True)
                p.write_bytes(b"")
            self.assertEqual({"ref/net8.0/A.dll", "lib/net11.0/B.dll"},
                             {p.relative_to(root).as_posix() for p in assemblies(root)})
            self.assertEqual("lib/net11.0/A.dll", implementation_assembly(root, "A.dll").relative_to(root).as_posix())

    def test_orphaned_cache_entry_without_receipt_refetches_cleanly(self):
        with tempfile.TemporaryDirectory() as directory:
            url = "https://api.nuget.org/orphan.json"
            cache_dir = Path(directory)
            (cache_dir / hashlib.sha256(url.encode()).hexdigest()).write_bytes(b"stale")
            with self.assertRaisesRegex(AuditError, "Not in offline cache"):
                Cache(cache_dir, offline=True).get(url)
            with patch("tooling.reftrace_audit.nuget.urlopen", return_value=served(b"fresh")):
                self.assertEqual(b"fresh", Cache(cache_dir).get(url))

    def test_source_requires_immutable_github_coordinate(self):
        repo = {"url": "https://github.com/a/b.git", "commit": "a" * 40}
        self.assertEqual("https://raw.githubusercontent.com/a/b/" + "a" * 40 + "/src/A.cs",
                         source_url(repo, "src/A.cs"))
        self.assertIsNone(source_url({**repo, "commit": "main"}, "src/A.cs"))
        with self.assertRaises(AuditError):
            source_url(repo, "../outside")

    def test_offline_cache_miss_is_not_silent_success(self):
        with tempfile.TemporaryDirectory() as directory:
            cache = Cache(Path(directory), offline=True)
            with self.assertRaises(AuditError):
                cache.get("https://api.nuget.org/missing")

    def test_gzip_response_and_offline_receipt_keep_the_same_bytes(self):
        with tempfile.TemporaryDirectory() as directory:
            url = "https://api.nuget.org/example.json"
            cache = Cache(Path(directory))
            with patch("tooling.reftrace_audit.nuget.urlopen", return_value=served(gzip.compress(b'{"value":1}'))):
                self.assertEqual(b'{"value":1}', cache.get(url))
            offline = Cache(Path(directory), offline=True)
            self.assertEqual(b'{"value":1}', offline.get(url))
            self.assertEqual(url, offline.receipts[url]["url"])

    def test_gzip_bomb_exceeding_limit_is_rejected_without_full_expansion(self):
        with tempfile.TemporaryDirectory() as directory:
            url = "https://api.nuget.org/bomb.json"
            cache = Cache(Path(directory))
            compressed = gzip.compress(b"A" * (64 * 1024))
            self.assertLess(len(compressed), 1024)
            with (patch("tooling.reftrace_audit.nuget.MAX_DOWNLOAD", 1024),
                  patch("tooling.reftrace_audit.nuget.urlopen", return_value=served(compressed))):
                with self.assertRaisesRegex(AuditError, "exceeds 256 MiB"):
                    cache.get(url)

    def test_modified_cache_is_rejected_against_its_receipt(self):
        with tempfile.TemporaryDirectory() as directory:
            url = "https://api.nuget.org/example.json"
            cache = Cache(Path(directory))
            with patch("tooling.reftrace_audit.nuget.urlopen", return_value=served(b"original")):
                cache.get(url)
            (Path(directory) / hashlib.sha256(url.encode()).hexdigest()).write_bytes(b"changed")
            with self.assertRaisesRegex(AuditError, "Cached bytes"):
                Cache(Path(directory), offline=True).get(url)

    def test_decompiled_diff_preserves_changed_member_text(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            before, after = root / "before", root / "after"
            before.mkdir(); after.mkdir()
            (before / "A.cs").write_text("public int Old();\n")
            (after / "A.cs").write_text("public int New();\n")
            paths = compare(before, after, root)
            self.assertEqual(1, len(paths))
            text = Path(paths[0]).read_text()
            self.assertIn("-public int Old();", text)
            self.assertIn("+public int New();", text)

    def test_subprocess_failure_is_rejected(self):
        import sys
        with self.assertRaisesRegex(AuditError, "Command failed"):
            run([sys.executable, "-c", "raise SystemExit(9)"])

    def test_signature_diff_detects_changed_overload_with_same_member_name(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            before, after = root / "before", root / "after"
            before.mkdir(); after.mkdir()
            for folder, parameter in [(before, "System.Int32"), (after, "System.String")]:
                report = {"types": [{"name": "Example", "members": [
                    {"name": "Run", "signature": f"public System.Void Run({parameter} value)"}]}]}
                (folder / "Example.assembly.json").write_text(json.dumps(report))
            paths = compare(before, after, root)
            report = json.loads(Path(paths[0]).read_text())
            self.assertEqual(["Example::public System.Void Run(System.String value)"], report["added"])
            self.assertEqual(["Example::public System.Void Run(System.Int32 value)"], report["removed"])



class FakeCache:
    """Answers each URL from a dict and records what was asked, with its cache kind."""

    def __init__(self, responses: dict[str, bytes]):
        self.responses, self.requests = responses, []

    def get(self, url, *, immutable=False):
        self.requests.append((url, immutable))
        if url not in self.responses:
            raise AuditError(f"HTTP 404: {url}")
        return self.responses[url]


class ReleaseTagTests(unittest.TestCase):
    """A package whose nuspec names no commit (TraceEvent) is read at its configured release tag."""
    TAG_URL = "https://api.github.com/repos/microsoft/perfview/git/ref/tags/v4.0.2"
    COMMIT = "e" * 40
    PROBES = {"sourceFiles": ["src/A.cs"],
              "sourceRelease": {"url": "https://github.com/microsoft/perfview", "tag": "v{version}"}}

    def tag(self, kind, sha):
        return json.dumps({"ref": "refs/tags/v4.0.2", "object": {"type": kind, "sha": sha}}).encode()

    def test_lightweight_tag_is_its_commit_and_the_lookup_is_mutable(self):
        cache = FakeCache({self.TAG_URL: self.tag("commit", self.COMMIT)})
        self.assertEqual(self.COMMIT, release_commit(cache, "https://github.com/microsoft/perfview.git", "v4.0.2"))
        self.assertEqual([(self.TAG_URL, False)], cache.requests)

    def test_annotated_tag_is_followed_to_its_commit(self):
        tag_object = "a" * 40
        cache = FakeCache({
            self.TAG_URL: self.tag("tag", tag_object),
            f"https://api.github.com/repos/microsoft/perfview/git/tags/{tag_object}":
                json.dumps({"object": {"type": "commit", "sha": self.COMMIT}}).encode()})
        self.assertEqual(self.COMMIT, release_commit(cache, "https://github.com/microsoft/perfview", "v4.0.2"))

    def test_tag_that_is_not_a_commit_or_not_on_github_is_rejected(self):
        with self.assertRaises(AuditError):
            release_commit(FakeCache({self.TAG_URL: self.tag("tree", "b" * 40)}),
                           "https://github.com/microsoft/perfview", "v4.0.2")
        with self.assertRaises(AuditError):
            release_commit(FakeCache({}), "https://gitlab.com/a/b", "v1")
        with self.assertRaises(AuditError):
            release_commit(FakeCache({}), "https://github.com/a/b", "../v1")

    def test_assembly_commit_is_read_from_the_informational_version(self):
        self.assertEqual(self.COMMIT, assembly_commit("4.0.2+" + self.COMMIT))
        self.assertIsNone(assembly_commit("4.0.2"))
        self.assertIsNone(assembly_commit("4.0.2+abc"))
        self.assertIsNone(assembly_commit(None))

    def collect(self, declared, responses, built_from=None):
        with tempfile.TemporaryDirectory() as directory:
            return collect_source(declared, self.PROBES, "4.0.2", built_from, FakeCache(responses), Path(directory))

    def test_source_without_nuspec_commit_is_read_at_the_tag_commit(self):
        raw = f"https://raw.githubusercontent.com/microsoft/perfview/{self.COMMIT}/src/A.cs"
        result = self.collect({}, {self.TAG_URL: self.tag("commit", self.COMMIT), raw: b"class A {}"},
                              built_from="9" * 40)
        self.assertEqual([("src/A.cs", raw, "retrieved-at-release-tag")],
                         [(s["file"], s["url"], s["status"]) for s in result["source"]])
        self.assertIn("not declared by the nupkg", result["sourceProvenance"])
        self.assertEqual({"tag": "v4.0.2", "commit": self.COMMIT, "assemblyCommit": "9" * 40,
                          "assemblyCommitMatches": False}, result["sourceRelease"])

    def test_tag_matching_the_assembly_commit_is_recorded(self):
        raw = f"https://raw.githubusercontent.com/microsoft/perfview/{self.COMMIT}/src/A.cs"
        result = self.collect({}, {self.TAG_URL: self.tag("commit", self.COMMIT), raw: b""}, built_from=self.COMMIT)
        self.assertTrue(result["sourceRelease"]["assemblyCommitMatches"])

    def test_nuspec_commit_wins_over_the_release_tag(self):
        declared = {"url": "https://github.com/microsoft/perfview", "commit": "c" * 40}
        raw = "https://raw.githubusercontent.com/microsoft/perfview/" + "c" * 40 + "/src/A.cs"
        result = self.collect(declared, {raw: b""})
        self.assertEqual("retrieved-at-nuspec-commit", result["source"][0]["status"])
        self.assertNotIn("sourceRelease", result)

    def test_non_github_nuspec_commit_falls_back_to_the_release_tag(self):
        declared = {"url": "https://dev.azure.com/dnceng/internal/_git/perfview", "commit": "c" * 40}
        raw = f"https://raw.githubusercontent.com/microsoft/perfview/{self.COMMIT}/src/A.cs"
        result = self.collect(declared, {self.TAG_URL: self.tag("commit", self.COMMIT), raw: b"class A {}"},
                              built_from="c" * 40)
        self.assertEqual([("src/A.cs", raw, "retrieved-at-release-tag")],
                         [(s["file"], s["url"], s["status"]) for s in result["source"]])
        self.assertEqual({"tag": "v4.0.2", "commit": self.COMMIT, "assemblyCommit": "c" * 40,
                          "assemblyCommitMatches": False}, result["sourceRelease"])

    def test_github_url_with_extra_path_segments_falls_back_to_release_tag(self):
        declared = {"url": "https://github.com/microsoft/perfview/tree/main", "commit": "c" * 40}
        raw = f"https://raw.githubusercontent.com/microsoft/perfview/{self.COMMIT}/src/A.cs"
        result = self.collect(declared, {self.TAG_URL: self.tag("commit", self.COMMIT), raw: b"class A {}"})
        self.assertEqual([("src/A.cs", raw, "retrieved-at-release-tag")],
                         [(s["file"], s["url"], s["status"]) for s in result["source"]])

    def test_missing_tag_leaves_the_source_unavailable(self):
        result = self.collect({}, {})
        self.assertEqual(["unavailable"], [s["status"] for s in result["source"]])
        self.assertIn("404", result["source"][0]["error"])


class CutOffDownloadTests(unittest.TestCase):
    """A real local server cuts each body off; the real urllib client reads it through Cache.get."""

    @classmethod
    def setUpClass(cls):
        cls.server = CutOffServer()
        threading.Thread(target=cls.server.serve_forever, daemon=True).start()

    @classmethod
    def tearDownClass(cls):
        cls.server.shutdown()
        cls.server.server_close()

    def fetch(self, path: str, *, immutable: bool):
        """Returns (bytes or the AuditError, cached file names, requests the server saw)."""
        port = self.server.server_address[1]

        def local(request, timeout):
            target = f"http://127.0.0.1:{port}{urlparse(request.full_url).path}"
            return urlopen(Request(target, headers=dict(request.header_items())), timeout=timeout)

        self.server.requests.clear()
        with tempfile.TemporaryDirectory() as directory:
            cache = Cache(Path(directory))
            with (patch("tooling.reftrace_audit.nuget.urlopen", side_effect=local),
                  patch("tooling.reftrace_audit.nuget.time.sleep")):
                try:
                    result = cache.get(f"https://api.nuget.org{path}", immutable=immutable)
                except AuditError as error:
                    result = error
            return result, sorted(item.name for item in Path(directory).iterdir()), self.server.requests.get(path, 0)

    def test_body_shorter_than_its_content_length_is_retried_and_never_cached(self):
        for immutable in (True, False):
            with self.subTest(immutable=immutable):
                result, cached, requests = self.fetch("/length", immutable=immutable)
                self.assertIsInstance(result, AuditError)
                self.assertIn("400 bytes received, 600 more expected", str(result))
                self.assertEqual([], cached)
                self.assertEqual(3, requests)
        result, cached, requests = self.fetch("/length-complete", immutable=True)
        self.assertEqual(b"x" * 1000, result)
        self.assertEqual(2, len(cached))
        self.assertEqual(1, requests)

    def test_cut_off_chunked_body_is_retried_and_never_cached(self):
        for immutable in (True, False):
            with self.subTest(immutable=immutable):
                result, cached, requests = self.fetch("/chunked", immutable=immutable)
                self.assertIsInstance(result, AuditError)
                self.assertIn("Incomplete download", str(result))
                self.assertEqual([], cached)
                self.assertEqual(3, requests)

    def test_body_without_length_or_chunking_is_not_immutable_evidence(self):
        result, cached, requests = self.fetch("/neither", immutable=True)
        self.assertIsInstance(result, AuditError)
        self.assertIn("neither Content-Length nor chunked encoding", str(result))
        self.assertEqual([], cached)
        self.assertEqual(1, requests)
        # Mutable metadata is cached for an hour and refetched; its readers parse it as JSON.
        result, cached, requests = self.fetch("/neither", immutable=False)
        self.assertEqual(b"x" * 400, result)
        self.assertEqual(2, len(cached))


if __name__ == "__main__":
    unittest.main()
