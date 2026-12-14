"""将本次 helper 的发行声明与 Vernext 的 MIT 许可汇总为离线可读原文。"""
from html.parser import HTMLParser
from pathlib import Path
import sys


class NoticeText(HTMLParser):
    """保留正文、预格式文本、折叠段落和外部链接。"""

    def __init__(self):
        super().__init__()
        self.body = False
        self.parts = []
        self.link = None

    def handle_starttag(self, tag, attrs):
        if tag == "body":
            self.body = True
        if self.body and tag == "a":
            self.link = dict(attrs).get("href")
        if self.body and tag == "br":
            self.parts.append("\n")

    def handle_endtag(self, tag):
        if tag == "body":
            self.body = False
        if self.body and tag == "a" and self.link:
            if not self.link.startswith("#") and self.parts[-1:] != [self.link]:
                self.parts.append(f" ({self.link})")
            self.link = None

    def handle_data(self, data):
        if self.body:
            self.parts.append(data)


def build(assets, project_license):
    """只使用本次签名暂存区的依赖声明，NuGet 另行打包未经转换的原件。"""
    sections = [project_license.read_text(encoding="utf-8-sig")]
    for path in sorted((assets / "licenses").iterdir()):
        source = path.read_text(encoding="utf-8-sig")
        if path.suffix == ".html":
            parser = NoticeText()
            parser.feed(source)
            parser.close()
            source = "".join(parser.parts).strip()
        if not source.strip():
            raise ValueError(f"Empty license: {path}")
        sections.append(f"{path.name}\n\n{source}")
    (assets / "license-text.txt").write_bytes("\n\n".join(sections).encode("utf-8"))


if __name__ == "__main__":
    build(Path(sys.argv[1]), Path(sys.argv[2]) if len(sys.argv) > 2 else Path(__file__).resolve().parents[1] / "LICENSE.txt")
