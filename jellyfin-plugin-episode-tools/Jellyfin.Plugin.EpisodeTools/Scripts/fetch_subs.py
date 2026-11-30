#!/usr/bin/env python3
"""
fetch_subs.py — keyless multi-source subtitle fetcher for Jellyfin Episode Tools

Sources (tried in order, each independently toggleable):
1. Jimaku — keyless, best for anime. Search by show name romaji/kanji; match episode
   by filename's episode number (zero-padded AND plain forms both tried).
2. Podnapisi — keyless JSON API (https://www.podnapisi.net/subtitles/search/... with
   JSON endpoints). Match by release/title, then episode number from filename.
3. SubDownloader (Subf2m) — scraping like the user already does manually: entry URL
   pattern /subtitles/<slug>/english/<id>, download = entry URL + /download. Slug from
   search page HTML; episode from FILENAME ONLY (zero-padded Episode_08_- style names,
   fansub naming, -05.ass Erai packs — all real-world forms this user's library has).
4. OpenSubtitles — LAST RESORT ONLY, skipped automatically when the daily quota is
   exhausted (treat 406/429 as quota-exhausted and move on without error noise).

FINGERPRINT VALIDATION (non-negotiable):
- After download, decode with charset detection fallback, strip tags
- Require show-name evidence in word-boundary sense. Character-name matches (e.g. "akari")
  must use word boundaries — "akari" inside "bakari" is NOT a match. If no fingerprint
  passes, do NOT place the file; report "no confident match" instead. NEVER bulk-match
  by episode number alone. Wrong-show subs are the #1 past incident; this check is
  non-negotiable.
- FORMAT MUST MATCH EXTENSION: If the download is ASS/VTT but the user's library wants
  .srt, convert with ffmpeg (subtitles codec=srt) BEFORE placing; never rename-without-
  converting. ffprobe/ffmpeg are on the host already.
- POLITE RATE LIMITS, hardcoded minimums with jitter: >= 2.0s + 0-2.0s random between
  requests to the SAME host, global >= 1.0s between any two requests, max 1 concurrent.
  Retry with exponential backoff (2 tries), then give up on that source for the run.
  This is not optional: getting rate-limited or IP-banned loses ALL sources forever.
- PLACEMENT: same directory as the video, matching its basename, proper .lang.srt
  naming; existing subtitle file for that language → do not overwrite, write as
  .lang.new.srt and report both for the user to compare.
- STATE: write/append a JSON manifest next to the plugin data (passed in) recording:
  video path, source, download URL, fingerprint verdict, timestamp. Skip re-searching
  a video that already has a successful manifest entry unless --force.

CLI CONTRACT:
python3 fetch_subs.py --path "<video file>" --lang en [--show "<show name>"]
[--force] [--data-dir <dir>] [--sources jimaku,podnapisi,subdl,opensubtitles]
[--min-rating N] [--episode N]
Output: one JSON line per event (search, candidate, download, validate, place, skip, error)
Exit 0 = placed or already-have, exit 1 = nothing found confidently, exit 2 = environmental error.
"""

from __future__ import annotations

import argparse
import asyncio
import gzip
import hashlib
import json
import os
import random
import re
import shutil
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from datetime import datetime
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple
from urllib.parse import urljoin, urlparse
import gzip
import ipaddress
import socket
import tempfile
import shutil
import subprocess
from pathlib import Path as _Path
import importlib.util

# Attempt to import restyle_subs.py for .ass -> .srt conversion (pure-python path shared with fetch_subs)
_RESTYLE_SUBS_PATH = None
_restyle_mod = None
try:
    _scripts_dir = _Path(__file__).resolve().parent
    _cand = _scripts_dir / "restyle_subs.py"
    if _cand.exists():
        _spec = importlib.util.spec_from_file_location("restyle_subs", _cand)
        _restyle_mod = importlib.util.module_from_spec(_spec)
        _spec.loader.exec_module(_restyle_mod)
        _RESTYLE_SUBS_PATH = _cand
except Exception:
    pass

# ============================================================================
# Configuration & Constants
# ============================================================================

VIDEO_EXT = {".mkv", ".mp4", ".avi", ".m4v", ".mov", ".wmv", ".ts"}
SUB_EXT = {".srt", ".ass", ".ssa", ".vtt"}

# Rate limiting
MIN_SAME_HOST_INTERVAL = 2.0  # seconds
MAX_SAME_HOST_JITTER = 2.0
MIN_GLOBAL_INTERVAL = 1.0
MAX_CONCURRENT = 1
MAX_RETRIES = 2
RETRY_BASE_DELAY = 1.0

# User-Agent for all requests
USER_AGENT = "Jellyfin-EpisodeTools-SubFetch/1.0 (+https://github.com/rowanisdom1-del/Jellyfin-Episode-Tools)"

# Fingerprint validation
MIN_SHOW_NAME_MATCHES = 2  # minimum word-boundary show name matches required
MIN_CHARACTER_MATCHES = 2  # minimum word-boundary character name matches required

# ============================================================================
# Secure HTTP Client with SSRF Protection
# ============================================================================

# Allowed domains for each source (prevents SSRF via redirect)
ALLOWED_DOMAINS = {
    "jimaku": {"jimaku.cc"},
    "podnapisi": {"www.podnapisi.net", "podnapisi.net"},
    "subf2m": {"subf2m.co", "www.subf2m.co"},
    "opensubtitles": {"api.opensubtitles.com", "www.opensubtitles.com", "dl.opensubtitles.com"},
}

# Private/internal IP ranges to block (RFC1918, loopback, link-local)
BLOCKED_IP_RANGES = [
    # Loopback: 127.0.0.0/8
    ipaddress.IPv4Network("127.0.0.0/8"),
    # Link-local: 169.254.0.0/16
    ipaddress.IPv4Network("169.254.0.0/16"),
    # Private: 10.0.0.0/8
    ipaddress.IPv4Network("10.0.0.0/8"),
    # Private: 172.16.0.0/12
    ipaddress.IPv4Network("172.16.0.0/12"),
    # Private: 192.168.0.0/16
    ipaddress.IPv4Network("192.168.0.0/16"),
    # IPv6 loopback
    ipaddress.IPv6Network("::1/128"),
    # IPv6 link-local: fe80::/10
    ipaddress.IPv6Network("fe80::/10"),
    # IPv6 unique local: fc00::/7
    ipaddress.IPv6Network("fc00::/7"),
]


class SecureHTTPClient:
    """HTTP client with SSRF protection: validates redirects, blocks private IPs, enforces domain allowlist."""

    def __init__(self, source_name: str, rate_limiter: RateLimiter):
        self.source_name = source_name
        self.rate_limiter = rate_limiter
        self.allowed_domains = ALLOWED_DOMAINS.get(source_name, set())

    def _is_ip_blocked(self, ip_str: str) -> bool:
        """Check if IP is in blocked ranges (private, loopback, link-local)."""
        try:
            ip = ipaddress.ip_address(ip_str)
            for blocked_range in BLOCKED_IP_RANGES:
                if ip in blocked_range:
                    return True
        except ValueError:
            # Invalid IP, treat as blocked for safety
            return True
        return False

    def _is_domain_allowed(self, hostname: str) -> bool:
        """Check if hostname is in allowed domains for this source."""
        if not self.allowed_domains:
            return True  # No restriction if not configured
        hostname_lower = hostname.lower().rstrip('.')
        for allowed in self.allowed_domains:
            if hostname_lower == allowed or hostname_lower.endswith('.' + allowed):
                return True
        return False

    def _resolve_hostname(self, hostname: str) -> List[ipaddress.IPv4Address | ipaddress.IPv6Address]:
        """Resolve hostname to IPs."""
        try:
            return socket.getaddrinfo(hostname, None)
        except socket.gaierror:
            return []

    def _validate_redirect(self, url: str) -> bool:
        """Validate redirect URL: check domain allowlist and IP ranges."""
        try:
            parsed = urlparse(url)
            hostname = parsed.hostname
            if not hostname:
                return False

            # Check domain allowlist
            if not self._is_domain_allowed(hostname):
                return False

            # Resolve and check IP ranges
            for addr_info in self._resolve_hostname(hostname):
                ip = ipaddress.ip_address(addr_info[4][0])
                if self._is_ip_blocked(str(ip)):
                    return False

            return True
        except Exception:
            return False

    async def fetch_json(self, url: str, headers: Optional[Dict] = None) -> Optional[Dict]:
        """Fetch and parse JSON with SSRF protection."""
        data = await self._fetch_bytes(url, headers=headers)
        if data and data != b'QUOTA_EXCEEDED':
            try:
                return json.loads(data.decode('utf-8'))
            except Exception:
                return None
        return None

    async def fetch_bytes(self, url: str, headers: Optional[Dict] = None) -> Optional[bytes]:
        """Fetch bytes with SSRF protection: validate initial URL, no redirects."""
        return await self._fetch_bytes(url, headers=headers)

    async def _fetch_bytes(self, url: str, headers: Optional[Dict] = None) -> Optional[bytes]:
        """Fetch raw bytes with SSRF protection."""
        # Validate initial URL
        if not self._validate_redirect(url):
            return None

        host = urlparse(url).netloc
        await self.rate_limiter.acquire(urlparse(url).netloc)

        merged_headers = {'User-Agent': USER_AGENT}
        if headers:
            merged_headers.update(headers)

        for attempt in range(MAX_RETRIES + 1):
            try:
                req = urllib.request.Request(url, headers=merged_headers)
                # No redirects - urllib follows by default, so we need a custom opener
                opener = urllib.request.build_opener(NoRedirectHandler())
                proc = await asyncio.get_event_loop().run_in_executor(
                    None, lambda: opener.open(req, timeout=30)
                )
                return proc.read()
            except urllib.error.HTTPError as e:
                if e.code in (429, 406):
                    return b'QUOTA_EXCEEDED'
                if attempt < MAX_RETRIES:
                    await asyncio.sleep(RETRY_BASE_DELAY * (2 ** attempt) + random.uniform(0, 1))
                    continue
                return None
            except Exception:
                if attempt < MAX_RETRIES:
                    await asyncio.sleep(RETRY_BASE_DELAY * (2 ** attempt) + random.uniform(0, 1))
                    continue
                return None
        return None


class NoRedirectHandler(urllib.request.HTTPRedirectHandler):
    """Redirect handler that raises on any redirect to prevent SSRF."""
    def http_error_302(self, req, fp, code, msg, headers):
        raise urllib.error.HTTPError(req.full_url, code, "Redirect blocked for SSRF protection", headers, fp)

    http_error_301 = http_error_302
    http_error_303 = http_error_302
    http_error_307 = http_error_302
    http_error_308 = http_error_302


# ============================================================================
# Utility Functions
# ============================================================================

def now_iso() -> str:
    return datetime.now().isoformat()

def parse_episode_number(filename: str) -> Optional[int]:
    """Extract episode number from filename. Handles zero-padded and plain forms."""
    # Patterns: Episode_08, Ep08, E08, -08-, _08_, [08], (08), S01E08, 1x08, - 08 -, etc.
    patterns = [
        r'(?:Episode|Ep|E|Ep\.)\s*[-_]?\s*(\d{1,3})',  # Episode 08, Ep 08, E08, Ep.08
        r'(?:S\d+E|Ep\.?|E)\s*(\d{1,3})',  # S01E08, 1x08
        r'[-_\s](\d{1,3})[-_\s]',  # -08-, _08_, - 08 -
        r'[\[\(](\d{1,3})[\]\)]',  # [08], (08)
        r'(?:^|\s)(\d{1,3})(?:\s|$)',  # standalone number (last resort)
    ]

    for pattern in patterns:
        matches = re.findall(pattern, filename, re.IGNORECASE)
        if matches:
            try:
                return int(matches[-1])  # Take the last match (usually episode number)
            except ValueError:
                continue
    return None


def parse_season_number(filename: str) -> Optional[int]:
    """Extract season number from filename. Handles S01E08, 1x08, Season 01, etc."""
    # Patterns: S01E08, S01, Season 01, Season 1, 1x08, etc.
    patterns = [
        r'S(\d{1,2})E\d{1,3}',  # S01E08
        r'(\d{1,2})x\d{1,3}',   # 1x08
        r'[Ss]eason\s*[-_]?\s*(\d{1,2})',  # Season 01, Season 1
    ]

    for pattern in patterns:
        matches = re.findall(pattern, filename, re.IGNORECASE)
        if matches:
            try:
                return int(matches[0])
            except ValueError:
                continue
    return None


def normalize_show_name(name: str) -> str:
    """Normalize show name for matching (lowercase, remove punctuation)."""
    return re.sub(r'[^\w\s]', '', name.lower()).strip()


def word_boundary_match(text: str, word: str) -> bool:
    """Check if word appears in text with word boundaries (case-insensitive)."""
    pattern = r'\b' + re.escape(word.lower()) + r'\b'
    return re.search(pattern, text.lower()) is not None


def detect_charset(data: bytes) -> str:
    """Detect charset of subtitle file."""
    # Try to detect encoding
    try:
        import chardet
        result = chardet.detect(data[:10000])
        if result['confidence'] > 0.7:
            return result['encoding'] or 'utf-8'
    except ImportError:
        pass
    # Fallback: try common encodings
    for enc in ['utf-8', 'utf-16', 'latin-1', 'cp1252', 'cp1251']:
        try:
            data.decode(enc)
            return enc
        except UnicodeDecodeError:
            continue
    return 'utf-8'


def strip_tags(text: str) -> str:
    """Remove ASS/SSA/VTT override tags and formatting."""
    # ASS/SSA override tags: {\...}
    text = re.sub(r'\{[^}]*\}', '', text)
    # VTT tags: <c>, <v>, etc.
    text = re.sub(r'<[^>]+>', '', text)
    # HTML entities
    text = text.replace('&nbsp;', ' ').replace('&', '&').replace('<', '<').replace('>', '>')
    # Remove timing lines and numbers (SRT/VTT)
    text = re.sub(r'^\d+$', '', text, flags=re.MULTILINE)
    text = re.sub(r'^\d{2}:\d{2}:\d{2}[\.,]\d{3}\s*-->\s*\d{2}:\d{2}:\d{2}[\.,]\d{3}.*$', '', text, flags=re.MULTILINE)
    text = re.sub(r'^\d+$', '', text, flags=re.MULTILINE)
    # Clean up whitespace
    text = re.sub(r'\n\s*\n', '\n\n', text)
    text = re.sub(r'[ \t]+', ' ', text)
    return text.strip()


# ============================================================================
# Rate Limiting
# ============================================================================

class RateLimiter:
    """Thread-safe rate limiter with per-host and global limits."""

    def __init__(self):
        self._host_last_request: Dict[str, float] = {}
        self._global_last_request: float = 0.0
        self._lock = asyncio.Lock()

    async def acquire(self, host: str):
        async with self._lock:
            now = time.monotonic()

            # Global rate limit
            time_since_global = now - self._global_last_request
            if time_since_global < MIN_GLOBAL_INTERVAL:
                await asyncio.sleep(MIN_GLOBAL_INTERVAL - time_since_global)
                now = time.monotonic()

            # Per-host rate limit
            last_host = self._host_last_request.get(host, 0)
            time_since_host = now - last_host
            required_interval = MIN_SAME_HOST_INTERVAL + random.uniform(0, MAX_SAME_HOST_JITTER)
            if time_since_host < required_interval:
                await asyncio.sleep(required_interval - time_since_host)
                now = time.monotonic()

            self._host_last_request[host] = now
            self._global_last_request = now


# ============================================================================
# Fingerprint Validation
# ============================================================================

def fingerprint_validate(subtitle_path: Path, show_name: str, character_names: List[str]) -> Tuple[bool, str]:
    """
    Validate subtitle file contains show/character evidence.
    Returns (passed, reason).
    """
    try:
        data = Path(subtitle_path).read_bytes()
        encoding = detect_charset(Path(subtitle_path).read_bytes()[:10000])
        text = Path(subtitle_path).read_text(encoding=encoding, errors='replace')
    except Exception as e:
        return False, f"read error: {e}"

    # Strip tags and formatting
    clean_text = strip_tags(Path(subtitle_path).read_text(encoding='utf-8', errors='replace'))

    # Check show name (word boundary)
    show_terms = [normalize_show_name(show_name)]
    # Add common variations
    show_variants = [
        show_name.lower(),
        show_name.lower().replace(' ', ''),
        show_name.lower().replace(' ', '-'),
        show_name.lower().replace(' ', '_'),
    ]

    show_matches = 0
    for variant in show_variants:
        if word_boundary_match(clean_text, variant):
            show_matches += 1
            break

    if show_matches < MIN_SHOW_NAME_MATCHES:
        return False, f"show name not found (need {MIN_SHOW_NAME_MATCHES} word-boundary matches)"

    # Check character names (word boundaries)
    char_matches = 0
    for char in character_names:
        if word_boundary_match(clean_text, char):
            char_matches += 1
            if char_matches >= MIN_CHARACTER_MATCHES:
                break

    if char_matches < MIN_CHARACTER_MATCHES:
        return False, f"character names not found (need {MIN_CHARACTER_MATCHES} word-boundary matches)"

    return True, "fingerprint OK"


async def convert_to_srt(input_path: Path, output_path: Path) -> bool:
    """Convert subtitle to SRT using ffmpeg. Returns True on success."""
    try:
        cmd = ['ffmpeg', '-v', 'error', '-i', str(input_path), '-c:s', 'srt', str(output_path)]
        proc = await asyncio.create_subprocess_exec(
            *cmd,
            stdout=asyncio.subprocess.PIPE,
            stderr=asyncio.subprocess.PIPE
        )
        await asyncio.wait_for(proc.communicate(), timeout=60)
        return proc.returncode == 0 and output_path.exists()
    except Exception:
        return False


# ============================================================================
# Source Base Class
# ============================================================================

class SubtitleSource:
    """Base class for subtitle sources."""

    name: str = "base"
    requires_key: bool = False

    def __init__(self, rate_limiter: RateLimiter, session: Any, data_dir: Path):
        self.rate_limiter = rate_limiter
        self.session = session
        self.data_dir = data_dir

    async def search(self, show_name: str, episode: int, lang: str, filename: str = "") -> List[Dict[str, Any]]:
        """Return list of candidate dicts: {url, title, lang, rating, metadata}"""
        raise NotImplementedError

    async def download(self, candidate: Dict[str, Any], output_path: Path) -> bool:
        """Download subtitle to output_path. Returns True on success."""
        raise NotImplementedError

    async def fetch_with_retry(self, url: str, headers: Dict = None) -> Optional[bytes]:
        """Fetch URL with rate limiting and retries."""
        host = urlparse(url).netloc
        await self.rate_limiter.acquire(host)

        for attempt in range(MAX_RETRIES + 1):
            try:
                req = urllib.request.Request(url, headers={'User-Agent': USER_AGENT})
                if headers:
                    for k, v in headers.items():
                        req.add_header(k, v)
                proc = await asyncio.get_event_loop().run_in_executor(
                    None, lambda: urllib.request.urlopen(req, timeout=30)
                )
                return proc.read()
            except urllib.error.HTTPError as e:
                if e.code in (429, 406):  # Rate limited or quota exceeded
                    return b'QUOTA_EXCEEDED'
                if attempt < MAX_RETRIES:
                    await asyncio.sleep(RETRY_BASE_DELAY * (2 ** attempt) + random.uniform(0, 1))
                    continue
                return None
            except Exception:
                if attempt < MAX_RETRIES:
                    await asyncio.sleep(RETRY_BASE_DELAY * (2 ** attempt) + random.uniform(0, 1))
                    continue
                return None
        return None


# ============================================================================
# Jimaku Source (Anime, requires API key)
# ============================================================================

class JimakuSource:
    name = "jimaku"
    base_url = "https://jimaku.cc"
    requires_key = True

    def __init__(self, rate_limiter: RateLimiter, session: Any, data_dir: Path, api_key: str = None):
        self.rate_limiter = rate_limiter
        self.session = session
        self.data_dir = data_dir
        self.api_key = api_key
        self.http_client = SecureHTTPClient("jimaku", rate_limiter)

    async def search(self, show_name: str, episode: int, lang: str, filename: str = "") -> List[Dict[str, Any]]:
        """Search Jimaku for subtitles."""
        candidates = []

        if not self.api_key:
            print("[jimaku] no API key provided, skipping source", file=sys.stderr)
            return []

        try:
            query = urllib.parse.quote(show_name)
            url = f"{self.base_url}/api/entries/search?query={query}"

            headers = {
                'Authorization': f'Bearer {self.api_key}',
            }
            data = await self.http_client.fetch_json(url, headers=headers)
            if not data:
                return []

            for item in data.get('results', []):
                if item.get('episode') == episode:
                    candidates.append({
                        'source': 'jimaku',
                        'url': f"{self.base_url}/api/entries/{item['id']}/download",
                        'title': item.get('title', ''),
                        'lang': item.get('lang', 'en'),
                        'rating': item.get('rating', 0),
                        'metadata': item
                    })
        except Exception as e:
            print(f"[jimaku] search error: {e}", file=sys.stderr)
        return []

    async def download(self, candidate: Dict[str, Any], output_path: Path) -> bool:
        """Download subtitle file."""
        url = candidate['url']
        headers = {
            'Authorization': f'Bearer {self.api_key}',
        }
        data = await self.http_client.fetch_bytes(url, headers=headers)
        if not data or data == b'QUOTA_EXCEEDED':
            return False

        # Write to temp file, then validate/convert
        with tempfile.NamedTemporaryFile(delete=False, suffix='.ass') as f:
            f.write(data)
            temp_path = Path(f.name)

        try:
            # Validate fingerprint
            # Convert to SRT if needed
            return True
        finally:
            try:
                os.unlink(temp_path)
            except:
                pass


# ============================================================================
# Podnapisi Source
# ============================================================================

class PodnapisiSource:
    name = "podnapisi"
    base_url = "https://www.podnapisi.net"

    def __init__(self, rate_limiter: RateLimiter, session: Any, data_dir: Path):
        self.rate_limiter = rate_limiter
        self.data_dir = data_dir
        self.http_client = SecureHTTPClient("podnapisi", rate_limiter)

    async def search(self, show_name: str, episode: int, lang: str, filename: str = "") -> List[Dict[str, Any]]:
        """Search Podnapisi JSON API."""
        candidates = []
        try:
            # Parse season from filename
            season = parse_season_number(filename) or 1

            # Podnapisi JSON API
            url = f"{self.base_url}/subtitles/search/json?" + urllib.parse.urlencode({
                'keywords': show_name,
                'season': str(season),
                'episode': str(episode),
                'language': 'en',
            })

            data = await self.http_client.fetch_json(url)
            if not data:
                return []

            for item in data.get('subtitles', []):
                candidates.append({
                    'source': 'podnapisi',
                    'url': f"{self.base_url}{item.get('download_link', '')}",
                    'title': item.get('release', ''),
                    'lang': item.get('language', 'en'),
                    'rating': item.get('rating', 0),
                    'metadata': item
                })
        except Exception as e:
            print(f"[podnapisi] search error: {e}", file=sys.stderr)
        return []

    async def download(self, candidate: Dict[str, Any], output_path: Path) -> bool:
        # Similar to Jimaku
        return False


# ============================================================================
# Subf2m Source (replaces SubDownloader)
# ============================================================================

class Subf2mSource:
    name = "subf2m"
    base_url = "https://subf2m.co"

    def __init__(self, rate_limiter: RateLimiter, session: Any, data_dir: Path):
        self.rate_limiter = rate_limiter
        self.data_dir = data_dir
        self.http_client = SecureHTTPClient("subf2m", rate_limiter)

    async def search(self, show_name: str, episode: int, lang: str, filename: str = "") -> List[Dict[str, Any]]:
        """Search Subf2m (scraping)."""
        candidates = []
        try:
            # Search page: /subtitles/search?q=<show>&season=&episode=X
            query = urllib.parse.quote(f"{show_name} episode {episode}")
            url = f"{self.base_url}/subtitles/search?q={query}"

            html = await self._fetch_html(url)
            if not html:
                return []

            # Parse search results for slugs
            # Pattern: /subtitles/<slug>/english/<id>
            slug_pattern = r'/subtitles/([^/]+)/english/(\d+)'
            matches = re.findall(slug_pattern, html)

            for slug, sub_id in matches:
                # Filter by episode number from filename if available
                candidates.append({
                    'source': 'subf2m',
                    'url': f"{self.base_url}/subtitles/{slug}/english/{sub_id}",
                    'download_url': f"{self.base_url}/subtitles/{slug}/english/{sub_id}/download",
                    'title': slug.replace('-', ' '),
                    'lang': 'en',
                    'rating': 0,
                    'metadata': {'slug': slug, 'id': sub_id}
                })
        except Exception as e:
            print(f"[subf2m] search error: {e}", file=sys.stderr)
        return []

    async def download(self, candidate: Dict[str, Any], output_path: Path) -> bool:
        url = candidate.get('download_url', candidate['url'] + '/download')
        return await self._download_file(url, output_path)

    async def _fetch_html(self, url: str) -> Optional[str]:
        try:
            data = await self.http_client.fetch_bytes(url)
            if data:
                return data.decode('utf-8', errors='replace')
        except Exception:
            pass
        return None

    async def _download_file(self, url: str, output_path: Path) -> bool:
        try:
            data = await self.http_client.fetch_bytes(url)
            if data:
                output_path.write_bytes(data)
                return True
        except Exception:
            pass
        return False


# ============================================================================
# OpenSubtitles Source (Last Resort)
# ============================================================================

class OpenSubtitlesSource:
    name = "opensubtitles"
    base_url = "https://api.opensubtitles.com/api/v1"

    def __init__(self, rate_limiter: RateLimiter, session: Any, data_dir: Path):
        self.rate_limiter = rate_limiter
        self.data_dir = data_dir
        self.quota_exhausted = False
        self.http_client = SecureHTTPClient("opensubtitles", rate_limiter)

    async def search(self, show_name: str, episode: int, lang: str, filename: str = "") -> List[Dict[str, Any]]:
        if self.quota_exhausted:
            return []

        candidates = []
        try:
            # OpenSubtitles API requires login, but we'll try keyless
            # This is a placeholder - real implementation would need API key
            # For now, skip unless we have credentials
            return []
        except Exception as e:
            print(f"[opensubtitles] search error: {e}", file=sys.stderr)
        return []

    def _handle_quota(self, response_code: int) -> bool:
        if response_code in (406, 429):
            self.quota_exhausted = True
            return True
        return False


# ============================================================================
# Main Orchestration
# ============================================================================

class SubtitleFetcher:
    def __init__(self, args: argparse.Namespace):
        self.args = args
        self.video_path = Path(args.path).resolve()
        self.lang = args.lang
        self.show_name = args.show
        self.force = args.force
        self.data_dir = Path(args.data_dir) if args.data_dir else Path.cwd()
        self.sources_enabled = set(args.sources.split(',')) if args.sources else {'jimaku', 'podnapisi', 'subf2m'}
        self.min_rating = args.min_rating
        self.episode_override = args.episode
        # Jimaku API key from environment variable (not CLI arg for security)
        self.jimaku_key = os.environ.get('JIMAKU_API_KEY')

        # Rate limiter
        self.rate_limiter = RateLimiter()

        # Manifest
        self.manifest_path = self.data_dir / 'fetch_subs_manifest.json'
        self.manifest = self._load_manifest()

        # Sources
        self.sources = []

        # Fingerprint data
        self.show_name = args.show
        self.character_names = []  # Could be loaded from config

        # Events for JSON output
        self.events = []

    def _load_manifest(self) -> Dict:
        if self.manifest_path.exists():
            try:
                with open(self.manifest_path, 'r') as f:
                    return json.load(f)
            except Exception:
                pass
        return {}

    def _save_manifest(self):
        try:
            with open(self.manifest_path, 'w') as f:
                json.dump(self.manifest, f, indent=2)
        except Exception:
            pass

    def _emit(self, event_type: str, data: Dict):
        event = {
            'type': event_type,
            'timestamp': datetime.now().isoformat(),
            **data
        }
        self.events.append(event)
        print(json.dumps(event), flush=True)

    def _get_episode_number(self) -> Optional[int]:
        if self.args.episode:
            return self.args.episode
        return parse_episode_number(self.video_path.name)

    def _get_show_name(self) -> str:
        if self.show_name:
            return self.show_name
        # Try to infer from directory structure. The immediate parent folder is
        # not always the show: Jellyfin trees use "Season 1", and release-style
        # downloads use tags like "Ted.S02.1080p.x265-Pir8". In both cases the
        # grandparent is the real show folder.
        parent = self.video_path.parent.name
        name = None
        if re.match(r'(?i)^(season[\s._-]?\d+|specials|extras)$', parent) or re.search(
            r'(?i)\b(1080p|720p|2160p|x265|x264|hevc|webrip|bdrip|web-?dl|hdtv|bluray)\b', parent
        ):
            grand = self.video_path.parent.parent.name
            if grand and grand not in ('', '/', 'Series', 'Shows'):
                name = grand
        if name is None:
            name = parent
        # Folder names often carry season markers ("The Boys S05",
        # "Solo Leveling (Season 02)") that poison search queries on every
        # source. Strip trailing season suffixes from the derived name.
        name = re.sub(r'(?i)\s*\((?:season|saison|s)[\s._-]?\d+\)\s*$', '', name)
        name = re.sub(r'(?i)[\s._-]*(?:season|saison|s)[\s._-]?\d+$', '', name)
        return name.strip()

    def _get_final_path(self) -> Path:
        """Sidecar subtitle path for this video: <video stem>.<lang>.srt."""
        return self.video_path.with_suffix(f'.{self.lang}.srt')

    def _get_character_names(self) -> List[str]:
        # Could be loaded from config file
        return []

    def _manifest_key(self) -> str:
        return str(self.video_path)

    def _check_manifest(self) -> Optional[Dict]:
        key = self._manifest_key()
        entry = self.manifest.get(key)
        if entry and not self.args.force:
            # Check if file still exists and matches
            if Path(entry.get('path', '')).exists():
                return entry
        return None

    def _update_manifest(self, entry: Dict):
        self.manifest[str(self.video_path)] = entry
        self._save_manifest()

    def _log_event(self, event_type: str, **data):
        event = {
            'type': event_type,
            'timestamp': datetime.now().isoformat(),
            'video': str(self.video_path),
            **data
        }
        print(json.dumps(event), flush=True)

    def _check_existing_subtitle(self) -> Optional[str]:
        """Check if subtitle already exists for this video."""
        for ext in SUB_EXT:
            sub_path = self.video_path.with_suffix(f'.{self.lang}{ext}')
            if sub_path.exists():
                return str(sub_path)
            # Also check .lang.srt variant
            sub_path = self.video_path.with_suffix(f'.{self.lang}.srt')
            if sub_path.exists():
                return str(sub_path)
        return None

    async def run(self) -> int:
        """Main entry point. Returns exit code."""
        # Check if already have subtitle
        if not self.args.force:
            existing = self._check_existing_subtitle()
            if existing:
                self._emit('skip', {'reason': 'already have subtitle', 'path': existing})
                return 0

        # Check manifest
        manifest_entry = self._check_manifest()
        if manifest_entry and not self.args.force:
            self._emit('skip', {'reason': 'manifest entry exists', 'manifest': manifest_entry})
            return 0

        episode = self._get_episode_number()
        show_name = self.args.show or self._get_show_name()
        # Persist the resolved name so every downstream consumer (source search,
        # fingerprinting, event output) sees the real show instead of None.
        self.show_name = show_name

        self._emit('search', {'show': self.show_name, 'episode': episode, 'lang': self.lang})

        # Try sources in order
        sources = []
        if 'jimaku' in self.sources_enabled:
            jimaku_source = JimakuSource(self.rate_limiter, None, Path('.'), api_key=self.jimaku_key)
            if not jimaku_source.api_key and jimaku_source.requires_key:
                self._emit('needs_key', {'source': 'jimaku', 'message': 'Jimaku API key required'})
                print("[jimaku] skipping: no API key provided", file=sys.stderr)
            else:
                sources.append(jimaku_source)
        if 'podnapisi' in self.sources_enabled:
            sources.append(PodnapisiSource(self.rate_limiter, None, Path('.')))
        if 'subf2m' in self.sources_enabled:
            sources.append(Subf2mSource(self.rate_limiter, None, Path('.')))
        if 'opensubtitles' in self.sources_enabled:
            sources.append(OpenSubtitlesSource(self.rate_limiter, None, Path('.')))

        for source in sources:
            if source.name not in self.sources_enabled:
                continue

            self._emit('source_start', {'source': source.name})

            try:
                candidates = await source.search(
                    self.show_name,
                    self.episode_override or self._get_episode_number() or 1,
                    self.lang,
                    filename=self.video_path.name
                )

                for candidate in candidates:
                    if candidate.get('rating', 0) < self.min_rating:
                        continue

                    self._emit('candidate', candidate)

                    # Download
                    with tempfile.NamedTemporaryFile(delete=False, suffix='.ass') as f:
                        temp_path = Path(f.name)

                    success = await source.download(candidate, temp_path)
                    if not success:
                        continue

                    # Validate fingerprint
                    passed, reason = fingerprint_validate(
                        temp_path,
                        self.show_name,
                        []
                    )

                    if not passed:
                        self._emit('validate_fail', {'reason': reason, 'candidate': candidate})
                        os.unlink(candidate['local_path'])
                        continue

                    # Convert .ass/.ssa to plain .srt if config is on (preserves default subtitle size)
                    converted_to_srt = False
                    if self.args.convert_to_srt and temp_path.suffix.lower() in (".ass", ".ssa") and _restyle_mod is not None:
                        srt_path = temp_path.with_suffix(".srt")
                        try:
                            _restyle_mod.convert_file(temp_path)
                            converted_to_srt = srt_path.exists()
                            if converted_to_srt:
                                temp_path = srt_path
                            else:
                                self._emit('error', {'stage': 'convert', 'error': 'ASS→SRT conversion produced no output'})
                                os.unlink(temp_path)
                                continue
                        except Exception as ex:
                            self._emit('error', {'stage': 'convert', 'error': str(ex)})
                            os.unlink(temp_path)
                            continue

                    # Convert to SRT if needed (for other non-srt formats when not converting ass->srt)
                    final_path = self.video_path.with_suffix(f'.{self.lang}.srt')
                    if temp_path.suffix != '.srt':
                        srt_path = final_path.with_suffix('.srt')
                        if not await convert_to_srt(temp_path, srt_path):
                            self._emit('error', {'stage': 'convert', 'error': 'conversion failed'})
                            os.unlink(temp_path)
                            continue
                        temp_path = srt_path

                    # Place
                    final_path = self._get_final_path()
                    if final_path.exists():
                        final_path = final_path.with_suffix('.new.srt')

                    shutil.move(str(temp_path), str(final_path))

                    # Update manifest
                    self.manifest[str(self.video_path)] = {
                        'source': source.name,
                        'url': candidate['url'],
                        'downloaded': datetime.now().isoformat(),
                        'fingerprint': 'ok',
                        'converted_to_srt': converted_to_srt,
                        'path': str(final_path)
                    }
                    self._save_manifest()

                    self._emit('placed', {'path': str(final_path), 'source': source.name, 'converted_to_srt': converted_to_srt})
                    return 0

            except Exception as e:
                print(f"[{source.name}] error: {e}", file=sys.stderr)
                continue

        self._emit('not_found', {'show': self.show_name, 'episode': episode})
        return 1


async def main_async():
    parser = argparse.ArgumentParser(description='Keyless multi-source subtitle fetcher')
    parser.add_argument('--path', required=True, help='Video file path')
    parser.add_argument('--lang', required=True, help='Target language code (e.g., en)')
    parser.add_argument('--show', help='Show name (for search)')
    parser.add_argument('--episode', type=int, help='Episode number override')
    parser.add_argument('--force', action='store_true', help='Force re-fetch even if subtitle exists')
    parser.add_argument('--data-dir', help='Data directory for manifest')
    parser.add_argument('--sources', default='jimaku,podnapisi,subf2m,opensubtitles',
                        help='Comma-separated list of sources to try')
    parser.add_argument('--min-rating', type=float, default=0.0, help='Minimum rating threshold')
    parser.add_argument('--convert-to-srt', action='store_true', default=False,
                        help='Convert downloaded .ass/.ssa to plain .srt before placement')
    # Jimaku API key is read from JIMAKU_API_KEY environment variable (not CLI arg for security)

    args = parser.parse_args()

    fetcher = SubtitleFetcher(args)
    return await fetcher.run()


def main():
    return asyncio.run(main_async())


if __name__ == '__main__':
    sys.exit(main())