"""在 CI 检查仓库内文档链接、图片、版本号和脚本示例，外部网址不发请求。"""
from pathlib import Path
import re
import unittest
from urllib.parse import unquote
from xml.etree import ElementTree


ROOT = Path(__file__).resolve().parents[1]
README = (ROOT / "README.md").read_text(encoding="utf-8")


class Documentation(unittest.TestCase):
    def test_local_links_and_fences(self):
        docs = [ROOT / "README.md", ROOT / "CONTRIBUTING.md", *ROOT.glob("docs/**/*.md"), *ROOT.glob("deploy/**/*.md")]
        for path in docs:
            source = path.read_text(encoding="utf-8")
            with self.subTest(document=path.name):
                self.assertEqual(len(re.findall(r"^```", source, re.MULTILINE)) % 2, 0)
                for target in re.findall(r'\]\(([^)]+)\)|(?:href|src)="([^"]+)"', source):
                    link = unquote(target[0] or target[1]).split("#", 1)[0]
                    if not link or "://" in link:
                        continue
                    local = (path.parent / link).resolve()
                    self.assertTrue(local.is_relative_to(ROOT) and local.exists(), link)

    def test_homepage_tracks_release(self):
        version = ElementTree.parse(ROOT / "Directory.Build.props").findtext(".//Version")
        self.assertIn(version, README)
        previews = re.findall(r'!\[[^\]]+\]\((docs/images/[^)]+\.png)\)', README)
        self.assertGreaterEqual(len(previews), 1)
        for name in previews:
            image = (ROOT / name).read_bytes()
            self.assertTrue(image.startswith(b"\x89PNG\r\n\x1a\n"))
            self.assertGreater(int.from_bytes(image[16:20], "big"), 0)
            self.assertGreater(int.from_bytes(image[20:24], "big"), 0)


if __name__ == "__main__":
    unittest.main(verbosity=2)
