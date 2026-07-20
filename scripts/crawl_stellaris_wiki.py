#!/usr/bin/env python3
"""Export the latest revisions of a MediaWiki site to a local XML dump.

The generated file is compatible with the Stellaris Wiki indexer.  This script
uses the public MediaWiki API, respects robots.txt, rate-limits requests, and
does not attempt to bypass Cloudflare or other access controls.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
import time
from dataclasses import dataclass
from html import unescape as html_unescape
from pathlib import Path
from typing import Any, Iterable, Iterator
from urllib.error import HTTPError, URLError
from urllib.parse import quote, urlencode, urljoin, urlsplit, urlunsplit
from urllib.request import Request, urlopen
from urllib.robotparser import RobotFileParser
from xml.sax.saxutils import escape as xml_escape


DEFAULT_BASE_URL = "https://stellaris.paradoxwikis.com"
DEFAULT_OUTPUT = Path(r"D:\Stellari\Wiki\source\stellaris-wiki.xml")
DEFAULT_NAMESPACES = (0, 10, 828)
DEFAULT_BATCH_SIZE = 50
DEFAULT_DELAY = 1.0
DEFAULT_TIMEOUT = 30.0
DEFAULT_RETRIES = 5
PARTIAL_STATE_SUFFIX = ".state.json"


class CrawlerError(RuntimeError):
    """An expected, user-actionable crawler failure."""


@dataclass(frozen=True)
class SiteInfo:
    api_url: str
    base_url: str
    article_path: str
    sitename: str
    generator: str

    def page_url(self, title: str) -> str:
        article = self.article_path.replace("$1", quote(title.replace(" ", "_"), safe=":()/"))
        return urljoin(self.base_url + "/", article.lstrip("/"))


@dataclass(frozen=True)
class WikiPage:
    page_id: int
    title: str
    namespace: int
    revision_id: int
    timestamp: str
    text: str
    redirect_target: str | None = None


@dataclass(frozen=True)
class PartialCheckpoint:
    page_count: int
    last_end: int | None
    namespace: int | None
    title: str | None


def parse_namespaces(value: str) -> tuple[int, ...]:
    try:
        namespaces = tuple(dict.fromkeys(int(item.strip()) for item in value.split(",") if item.strip()))
    except ValueError as error:
        raise argparse.ArgumentTypeError("namespaces must be comma-separated integers") from error
    if not namespaces or any(namespace < 0 or namespace > 999 for namespace in namespaces):
        raise argparse.ArgumentTypeError("namespaces must contain values from 0 to 999")
    return namespaces


def redirect_target(text: str) -> str | None:
    match = re.match(r"^\s*#(?:redirect|重定向)\s*:?\s*\[\[([^\]|#]+)", text, flags=re.IGNORECASE)
    return match.group(1).strip() if match else None


def write_xml_header(stream: Any, site_info: SiteInfo, namespaces: tuple[int, ...]) -> None:
    stream.write('<?xml version="1.0" encoding="UTF-8"?>\n')
    stream.write('<mediawiki xmlns="http://www.mediawiki.org/xml/export-0.10/" version="0.10" xml:lang="en">\n')
    stream.write("  <siteinfo>\n")
    stream.write(f"    <sitename>{xml_escape(site_info.sitename)}</sitename>\n")
    stream.write(f"    <base>{xml_escape(site_info.page_url('Main Page'))}</base>\n")
    stream.write(f"    <generator>{xml_escape(site_info.generator)}</generator>\n")
    stream.write("    <case>first-letter</case>\n")
    stream.write("    <namespaces>\n")
    for namespace in namespaces:
        stream.write(f'      <namespace key="{namespace}">{namespace}</namespace>\n')
    stream.write("    </namespaces>\n  </siteinfo>\n")


def inspect_partial(partial: Path) -> PartialCheckpoint:
    """Find the last complete page without loading a possibly huge partial file."""
    page_open = b"<page>"
    page_close = b"</page>"
    carry = b""
    offset = 0
    current_start: int | None = None
    last_start: int | None = None
    last_end: int | None = None
    page_count = 0

    with partial.open("rb") as stream:
        while True:
            chunk = stream.read(1024 * 1024)
            if not chunk:
                break
            combined = carry + chunk
            base = offset - len(carry)
            cursor = 0
            while True:
                if current_start is None:
                    start = combined.find(page_open, cursor)
                    if start < 0:
                        break
                    current_start = base + start
                    cursor = start + len(page_open)
                end = combined.find(page_close, cursor)
                if end < 0:
                    break
                last_start = current_start
                last_end = base + end + len(page_close)
                page_count += 1
                current_start = None
                cursor = end + len(page_close)
            offset += len(chunk)
            overlap = max(len(page_open), len(page_close)) - 1
            carry = combined[-overlap:]

    namespace: int | None = None
    title: str | None = None
    if last_start is not None:
        with partial.open("rb") as stream:
            stream.seek(last_start)
            fragment = stream.read(128 * 1024)
        title_match = re.search(rb"<title>(.*?)</title>", fragment, flags=re.DOTALL)
        namespace_match = re.search(rb"<ns>(\d+)</ns>", fragment)
        if title_match:
            title = html_unescape(title_match.group(1).decode("utf-8", errors="replace"))
        if namespace_match:
            namespace = int(namespace_match.group(1))

    return PartialCheckpoint(page_count, last_end, namespace, title)


def load_partial_checkpoint(partial: Path, state_path: Path) -> PartialCheckpoint:
    inspected = inspect_partial(partial)
    if inspected.page_count <= 0:
        return inspected

    # The scan is authoritative for the byte boundary and page count.  The
    # sidecar is useful for an old/very large page whose header is outside the
    # bounded fragment read.
    namespace = inspected.namespace
    title = inspected.title
    if namespace is None or title is None:
        try:
            state = json.loads(state_path.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError):
            state = {}
        try:
            state_page_count = int(state.get("page_count", -1)) if isinstance(state, dict) else -1
            state_namespace = int(state["namespace"]) if isinstance(state, dict) else None
            state_title = str(state["title"]) if isinstance(state, dict) else None
        except (KeyError, TypeError, ValueError):
            state_page_count = -1
            state_namespace = None
            state_title = None
        if state_page_count == inspected.page_count and state_namespace is not None and state_title:
            namespace = state_namespace
            title = state_title
    return PartialCheckpoint(inspected.page_count, inspected.last_end, namespace, title)


def truncate_partial(partial: Path, last_end: int) -> None:
    with partial.open("r+b") as stream:
        stream.truncate(last_end)


def write_checkpoint(state_path: Path, namespace: int, title: str, page_count: int, revision_count: int) -> None:
    state_path.parent.mkdir(parents=True, exist_ok=True)
    temporary = Path(f"{state_path}.tmp")
    payload = {
        "schema": 1,
        "namespace": namespace,
        "title": title,
        "page_count": page_count,
        "revision_count": revision_count,
    }
    temporary.write_text(json.dumps(payload, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    temporary.replace(state_path)


class MediaWikiCrawler:
    def __init__(
        self,
        base_url: str,
        api_url: str | None,
        user_agent: str,
        delay: float,
        timeout: float,
        retries: int,
        batch_size: int,
        namespaces: tuple[int, ...],
    ) -> None:
        parsed = urlsplit(base_url.strip())
        if parsed.scheme not in {"http", "https"} or not parsed.netloc:
            raise CrawlerError("base-url must be an absolute http(s) URL")
        root_path = parsed.path.rstrip("/")
        if root_path.lower().endswith("/wiki"):
            root_path = root_path[:-5].rstrip("/")
        self.root_url = urlunsplit((parsed.scheme, parsed.netloc, root_path, "", "")).rstrip("/")
        self.api_url = (api_url or urljoin(self.root_url + "/", "api.php")).strip()
        self.user_agent = user_agent
        self.delay = max(0.0, delay)
        self.timeout = max(1.0, timeout)
        self.retries = max(0, retries)
        self.batch_size = max(1, min(50, batch_size))
        self.namespaces = namespaces
        self._last_request_at = 0.0
        self._robots = self._load_robots()
        self.site_info = self._load_site_info()

    def _load_robots(self) -> RobotFileParser:
        robots_url = urljoin(self.root_url + "/", "robots.txt")
        request = Request(robots_url, headers={"User-Agent": self.user_agent, "Accept": "text/plain,*/*;q=0.1"})
        try:
            with urlopen(request, timeout=self.timeout) as response:
                content = response.read().decode("utf-8", errors="replace")
        except HTTPError as error:
            if error.code == 403:
                raise CrawlerError(
                    f"robots.txt returned HTTP 403 for {robots_url}; the site is protected by an access challenge. "
                    "Use a permitted XML export or a permitted local mirror instead of bypassing it."
                ) from error
            if error.code == 404:
                print(f"warning: {robots_url} was not found; continuing with conservative rate limits", file=sys.stderr)
                content = "User-agent: *\nDisallow: /\n"
            else:
                raise CrawlerError(f"could not read robots.txt ({robots_url}): HTTP {error.code}") from error
        except (OSError, URLError) as error:
            raise CrawlerError(f"could not read robots.txt ({robots_url}): {error}") from error

        parser = RobotFileParser()
        parser.set_url(robots_url)
        parser.parse(content.splitlines())
        if not parser.can_fetch(self.user_agent, self.api_url):
            raise CrawlerError(f"robots.txt disallows this crawler user-agent from accessing {self.api_url}")
        return parser

    def _wait_for_rate_limit(self) -> None:
        wait = self.delay - (time.monotonic() - self._last_request_at)
        if wait > 0:
            time.sleep(wait)

    def _request_json(self, params: dict[str, Any]) -> dict[str, Any]:
        if not self._robots.can_fetch(self.user_agent, self.api_url):
            raise CrawlerError(f"robots.txt disallows access to {self.api_url}")
        query = urlencode({key: str(value) for key, value in params.items()})
        request_url = f"{self.api_url}?{query}"
        for attempt in range(self.retries + 1):
            self._wait_for_rate_limit()
            request = Request(
                request_url,
                headers={
                    "User-Agent": self.user_agent,
                    "Accept": "application/json",
                    "Accept-Encoding": "identity",
                },
            )
            self._last_request_at = time.monotonic()
            try:
                with urlopen(request, timeout=self.timeout) as response:
                    raw = response.read()
                payload = json.loads(raw.decode("utf-8"))
                if not isinstance(payload, dict):
                    raise CrawlerError(f"MediaWiki API returned a non-object response: {request_url}")
                if "error" in payload:
                    raise CrawlerError(f"MediaWiki API error: {payload['error']}")
                return payload
            except HTTPError as error:
                if error.code == 403:
                    if attempt >= self.retries:
                        raise CrawlerError(
                            f"MediaWiki API returned HTTP 403 after retries ({request_url}). The site may require "
                            "a browser challenge; this script will not bypass it. Wait and run again with --resume."
                        ) from error
                    self._sleep_before_retry(attempt, error.headers.get("Retry-After"), forbidden=True)
                    continue
                retryable = error.code == 429 or 500 <= error.code <= 599
                if not retryable or attempt >= self.retries:
                    raise CrawlerError(f"MediaWiki API request failed with HTTP {error.code}: {request_url}") from error
                retry_after = error.headers.get("Retry-After")
                self._sleep_before_retry(attempt, retry_after, forbidden=False)
            except (OSError, URLError, TimeoutError, json.JSONDecodeError) as error:
                if attempt >= self.retries:
                    raise CrawlerError(f"MediaWiki API request failed: {request_url}: {error}") from error
                self._sleep_before_retry(attempt, None, forbidden=False)
        raise CrawlerError("MediaWiki API request exhausted its retry budget")

    @staticmethod
    def _sleep_before_retry(attempt: int, retry_after: str | None, forbidden: bool) -> None:
        try:
            requested = float(retry_after) if retry_after else 0.0
        except ValueError:
            requested = 0.0
        if forbidden:
            # A 403 after many successful API calls is commonly a temporary rate
            # limit.  Back off more than for a normal transport error, but never
            # attempt to solve a browser challenge automatically.
            fallback = min(300.0, 15.0 * (attempt + 1))
        else:
            fallback = min(60.0, 2.0**attempt)
        time.sleep(max(requested, fallback))

    def _load_site_info(self) -> SiteInfo:
        payload = self._request_json({
            "action": "query",
            "meta": "siteinfo",
            "siprop": "general",
            "format": "json",
            "formatversion": "2",
        })
        general = payload.get("query", {}).get("general", {})
        if not isinstance(general, dict):
            raise CrawlerError("MediaWiki API did not return site information")
        base = str(general.get("server", self.root_url)).rstrip("/")
        article_path = str(general.get("articlepath", "/wiki/$1"))
        return SiteInfo(
            api_url=self.api_url,
            base_url=base,
            article_path=article_path,
            sitename=str(general.get("sitename", "Stellaris Wiki")),
            generator=str(general.get("generator", "MediaWiki")),
        )

    def iter_titles(self, namespace: int, start_after: str | None = None) -> Iterator[str]:
        continuation: dict[str, str] = {}
        while True:
            params: dict[str, Any] = {
                "action": "query",
                "list": "allpages",
                "apnamespace": namespace,
                "aplimit": self.batch_size,
                "apfilterredir": "all",
                "format": "json",
                "formatversion": "2",
            }
            if start_after and not continuation:
                # allpages starts at the supplied title.  The caller still
                # skips that title so a checkpoint is always exclusive.
                params["apfrom"] = start_after
            params.update(continuation)
            payload = self._request_json(params)
            pages = payload.get("query", {}).get("allpages", [])
            if not isinstance(pages, list):
                raise CrawlerError("MediaWiki API returned invalid allpages data")
            for page in pages:
                if isinstance(page, dict) and isinstance(page.get("title"), str):
                    yield page["title"]
            continuation_value = payload.get("continue")
            if not isinstance(continuation_value, dict) or "apcontinue" not in continuation_value:
                return
            continuation = {"apcontinue": str(continuation_value["apcontinue"]), "continue": str(continuation_value.get("continue", "-||"))}

    def fetch_pages(self, titles: list[str]) -> list[WikiPage]:
        if not titles:
            return []
        payload = self._request_json({
            "action": "query",
            "titles": "|".join(titles),
            "prop": "revisions",
            "rvprop": "ids|timestamp|content",
            "rvslots": "main",
            "format": "json",
            "formatversion": "2",
        })
        pages = payload.get("query", {}).get("pages", [])
        if not isinstance(pages, list):
            raise CrawlerError("MediaWiki API returned invalid page data")
        result: list[WikiPage] = []
        for page in pages:
            if not isinstance(page, dict) or "missing" in page:
                continue
            revisions = page.get("revisions", [])
            if not isinstance(revisions, list) or not revisions or not isinstance(revisions[0], dict):
                continue
            revision = revisions[0]
            slots = revision.get("slots", {})
            main = slots.get("main", {}) if isinstance(slots, dict) else {}
            if not isinstance(main, dict):
                main = {}
            text = main.get("content", main.get("*", ""))
            if not isinstance(text, str):
                text = ""
            result.append(WikiPage(
                page_id=int(page.get("pageid", 0)),
                title=str(page.get("title", "")),
                namespace=int(page.get("ns", 0)),
                revision_id=int(revision.get("revid", 0)),
                timestamp=str(revision.get("timestamp", "")),
                text=text,
                redirect_target=redirect_target(text) if page.get("redirect") else None,
            ))
        return result

    def export(self, output: Path, max_pages: int | None, force: bool, resume: bool) -> tuple[int, int]:
        output = output.resolve()
        output.parent.mkdir(parents=True, exist_ok=True)
        partial = Path(f"{output}.part")
        state_path = Path(f"{partial}{PARTIAL_STATE_SUFFIX}")
        if force and resume:
            raise CrawlerError("--force and --resume cannot be used together")
        if partial.exists() and not force and not resume:
            raise CrawlerError(f"partial output already exists: {partial}; use --resume or pass --force")
        if resume and not partial.exists():
            raise CrawlerError(f"cannot resume because partial output does not exist: {partial}")

        checkpoint: PartialCheckpoint | None = None
        if force:
            state_path.unlink(missing_ok=True)
        elif resume:
            checkpoint = load_partial_checkpoint(partial, state_path)
            if checkpoint.last_end is None or checkpoint.namespace is None or checkpoint.title is None:
                raise CrawlerError(f"could not find a complete page checkpoint in {partial}; use --force to restart")
            if checkpoint.namespace not in self.namespaces:
                raise CrawlerError(
                    f"checkpoint namespace {checkpoint.namespace} is not in the requested namespaces {self.namespaces}; "
                    "use --force to restart with the new namespace set"
                )
            truncate_partial(partial, checkpoint.last_end)

        page_count = checkpoint.page_count if checkpoint else 0
        revision_count = page_count
        resume_namespace = checkpoint.namespace if checkpoint else None
        resume_title = checkpoint.title if checkpoint else None

        open_mode = "a" if resume else "w"
        with partial.open(open_mode, encoding="utf-8", newline="\n") as stream:
            if resume:
                stream.write("\n")
            else:
                write_xml_header(stream, self.site_info, self.namespaces)

            try:
                for namespace in self.namespaces:
                    if resume_namespace is not None and namespace < resume_namespace:
                        continue
                    start_after = resume_title if resume_namespace == namespace else None
                    batch: list[str] = []
                    for title in self.iter_titles(namespace, start_after):
                        if resume_namespace == namespace and resume_title is not None and title <= resume_title:
                            continue
                        batch.append(title)
                        if len(batch) >= self.batch_size:
                            page_count, revision_count, last_title = self._write_batch(
                                stream, batch, page_count, revision_count, max_pages
                            )
                            stream.flush()
                            if last_title:
                                write_checkpoint(state_path, namespace, last_title, page_count, revision_count)
                            batch = []
                            if max_pages is not None and page_count >= max_pages:
                                break
                    if batch and (max_pages is None or page_count < max_pages):
                        page_count, revision_count, last_title = self._write_batch(
                            stream, batch, page_count, revision_count, max_pages
                        )
                        stream.flush()
                        if last_title:
                            write_checkpoint(state_path, namespace, last_title, page_count, revision_count)
                    if max_pages is not None and page_count >= max_pages:
                        break
            except Exception:
                stream.flush()
                raise
            stream.write("</mediawiki>\n")
        partial.replace(output)
        state_path.unlink(missing_ok=True)
        return page_count, revision_count

    def _write_batch(
        self,
        stream: Any,
        titles: list[str],
        page_count: int,
        revision_count: int,
        max_pages: int | None,
    ) -> tuple[int, int, str | None]:
        pages = self.fetch_pages(titles)
        pages_by_title = {page.title: page for page in pages}
        last_title: str | None = None
        for title in titles:
            if max_pages is not None and page_count >= max_pages:
                break
            last_title = title
            page = pages_by_title.get(title)
            if page is None:
                continue
            if page.page_id <= 0 or not page.title:
                continue
            stream.write("  <page>\n")
            stream.write(f"    <title>{xml_escape(page.title)}</title>\n")
            stream.write(f"    <ns>{page.namespace}</ns>\n")
            stream.write(f"    <id>{page.page_id}</id>\n")
            if page.redirect_target:
                stream.write(f'    <redirect title="{xml_escape(page.redirect_target)}" />\n')
            stream.write("    <revision>\n")
            stream.write(f"      <id>{page.revision_id}</id>\n")
            stream.write(f"      <timestamp>{xml_escape(page.timestamp)}</timestamp>\n")
            stream.write(f'      <text xml:space="preserve">{xml_escape(page.text)}</text>\n')
            stream.write("    </revision>\n  </page>\n")
            page_count += 1
            revision_count += 1
        print(f"downloaded pages: {page_count}", file=sys.stderr)
        return page_count, revision_count, last_title


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Export latest MediaWiki revisions for the Stellaris local indexer.")
    parser.add_argument("--base-url", default=DEFAULT_BASE_URL, help=f"MediaWiki site root (default: {DEFAULT_BASE_URL})")
    parser.add_argument("--api-url", help="Override the MediaWiki API URL, for installations using /w/api.php")
    parser.add_argument("--output", type=Path, default=DEFAULT_OUTPUT, help=f"XML output path (default: {DEFAULT_OUTPUT})")
    parser.add_argument("--namespaces", type=parse_namespaces, default=DEFAULT_NAMESPACES, help="Comma-separated namespaces (default: 0,10,828)")
    parser.add_argument("--batch-size", type=int, default=DEFAULT_BATCH_SIZE, help="Pages per API request, 1-50 (default: 50)")
    parser.add_argument("--delay", type=float, default=DEFAULT_DELAY, help="Minimum seconds between API requests (default: 1.0)")
    parser.add_argument("--timeout", type=float, default=DEFAULT_TIMEOUT, help="HTTP timeout in seconds (default: 30)")
    parser.add_argument("--retries", type=int, default=DEFAULT_RETRIES, help="Retries for 429/5xx/network errors (default: 5)")
    parser.add_argument("--user-agent", default="StellarisLocalWikiExporter/1.0 (+local user export)", help="HTTP user-agent")
    parser.add_argument("--max-pages", type=int, help="Stop after this many pages; useful for a small smoke export")
    parser.add_argument("--resume", action="store_true", help="Resume an existing .part file from its last complete page")
    parser.add_argument("--force", action="store_true", help="Discard and replace an existing .part file")
    return parser


def main(argv: Iterable[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    if args.batch_size < 1 or args.batch_size > 50:
        print("error: --batch-size must be between 1 and 50", file=sys.stderr)
        return 2
    if args.max_pages is not None and args.max_pages < 1:
        print("error: --max-pages must be positive", file=sys.stderr)
        return 2
    try:
        crawler = MediaWikiCrawler(
            base_url=args.base_url,
            api_url=args.api_url,
            user_agent=args.user_agent,
            delay=args.delay,
            timeout=args.timeout,
            retries=args.retries,
            batch_size=args.batch_size,
            namespaces=args.namespaces,
        )
        pages, revisions = crawler.export(args.output, args.max_pages, args.force, args.resume)
        print(f"completed: {pages} pages, {revisions} latest revisions")
        print(f"output: {args.output.resolve()}")
        return 0
    except KeyboardInterrupt:
        print("cancelled; the .part file was kept and is not used by the indexer", file=sys.stderr)
        return 130
    except CrawlerError as error:
        print(f"error: {error}", file=sys.stderr)
        return 1
    except Exception as error:
        print(f"unexpected error: {error.__class__.__name__}: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
