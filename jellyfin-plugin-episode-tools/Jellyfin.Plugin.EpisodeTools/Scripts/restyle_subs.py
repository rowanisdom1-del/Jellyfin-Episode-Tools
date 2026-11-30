#!/usr/bin/env python3
"""restyle_subs.py — convert styled .ass/.ssa subtitle files to plain .srt

Usage:
  python3 restyle_subs.py convert <file.ass> [file2.ass ...]   # convert to .srt, keep .ass.bak
  python3 restyle_subs.py report <file.ass> [file2.ass ...]    # report format, styles, line count

The script extracts dialogue text from ASS/SSA files, strips override tags and
sign/song layers (using clean_subs.py conventions), converts ASS timing to SRT
timing, and writes a clean .srt file. The original .ass is preserved as .ass.bak.

Requires: python3 stdlib only (no external deps). Uses ffmpeg when available for
conversion (codec=srt) as a first attempt, falls back to pure-python parsing.
"""
import argparse
import os
import re
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path
from typing import List, Tuple, Optional

# ============================================================================
# Reuse clean_subs.py conventions (imported as module when possible)
# ============================================================================

DIALOGUE_RE = re.compile(r"^Dialogue:\s*(.*)$")
OVERRIDE_RE = re.compile(r"\{[^}]*\}")
DRAW_CMD_RE = re.compile(r"(?<![A-Za-z0-9])[mlbncsMLBNCS](?:\s+-?\d+(?:\.\d+)?){2,}")
NUM_RUN_RE = re.compile(r"(?<![\w.])-?\d+(?:\.\d+)?(?:\s+-?\d+(?:\.\d+)?)+")

KEEP_M = {
    "am", "from", "him", "them", "team", "teams", "dream", "dreams",
    "room", "rooms", "home", "homes", "name", "names", "time", "times",
    "problem", "problems", "system", "systems", "bottom", "bottoms",
    "autumn", "welcome", "welcomes", "confirm", "confirms", "perform",
    "performs", "inform", "informs", "transform", "transforms", "platform",
    "platforms", "album", "albums", "income", "assume", "assumes",
    "consume", "consumes", "resume", "seem", "seems", "boom", "zoom",
    "film", "films", "storm", "storms", "warm", "calm", "gram",
    "program", "programs", "diagram", "paragraph", "symptom", "symptoms",
    "kingdom", "random", "medium", "stadium", "museum", "vacuum",
    "algorithm", "algorithms", "mom",
    "pm", "km", "cm", "ml",
}

MICRO_CUE_S = 0.25
MERGE_GAP_S = 0.12
MIN_DURATION_S = 0.3


def _norm_seg(s: str) -> str:
    return re.sub(r"[\s.,!?;:'\"-]+", "", s).casefold()


def strip_drawing_soup(text: str) -> str:
    """Remove coordinate soup glued to real text: "m 0 0 b 9 0 ...19.5Currently..."."""
    prev = None
    stripped = False
    while text and prev != text:
        prev = text
        new = DRAW_CMD_RE.sub(" ", text)
        new = NUM_RUN_RE.sub(" ", new)
        if new != text:
            stripped = True
        text = new
        if stripped:
            text = re.sub(r"(^|\s)([mlbncsMLBNCS])(?=\s|$)", r"\1 ", text)
    return re.sub(r"[ \t]+", " ", text).strip()


def strip_glued_m(text: str) -> str:
    """Remove the drawing "m" (moveto) that earlier conversions glued onto segment text."""
    out = []
    for word in text.split(" "):
        if not word:
            continue
        if re.fullmatch(r"[mM]+", word):
            if len(word) == 1 and out and re.search(r"\d$", out[-1]):
                out.append(word)
            continue
        stripped = word
        m = re.search(r"[mM]+$", stripped)
        if m and m.start() > 0 and stripped[m.start() - 1].isalpha() \
                and stripped.casefold() not in KEEP_M:
            stripped = stripped[:m.start()]
        if stripped:
            out.append(stripped)
    return " ".join(out)


def _norm_period(s: str, i: int, trusted: bool = False):
    """At position i find identical copies glued together, ignoring spaces and case."""
    idx = []
    buf = []
    for p in range(i, len(s)):
        if s[p] != " ":
            idx.append(p)
            buf.append(s[p].casefold())
    norm = "".join(buf)
    m_len = len(norm)
    for L in range(3, m_len // 2 + 1):
        if norm[:L] != norm[L:2 * L]:
            continue
        if not re.search(r"[a-z0-9]", norm[:L]):
            continue
        seam = idx[L]
        spaced = seam - 1 >= i and s[seam - 1] == " "
        if spaced and L < 12:
            continue
        b = seam - 1
        while b >= i and s[b].isalnum():
            b -= 1
        if seam - 1 - b == 1:
            continue
        a = seam
        while a < len(s) and s[a].isalnum():
            a += 1
        if a - seam == 1:
            continue
        k = 2
        while L * (k + 1) <= m_len and norm[L * k:L * (k + 1)] == norm[:L]:
            k += 1
        first_end = idx[L]
        unit = s[i:first_end]
        if " " in unit and i > 0 and not trusted and s[i - 1].isalnum():
            b1 = i
            while b1 > 0 and s[b1 - 1].isalnum():
                b1 -= 1
            c2 = idx[L]
            b2 = c2
            while b2 > 0 and s[b2 - 1].isalnum():
                b2 -= 1
            if b1 < i and s[b1:i] == s[b2:c2]:
                continue
        unit_norm = "".join(ch.casefold() for ch in unit if ch != " ")
        for Lp in range(3, len(unit_norm) // 2 + 1):
            if unit_norm[:Lp] == unit_norm[Lp:2 * Lp] and re.search(r"[a-z0-9]", unit_norm[:Lp]):
                break
        else:
            consume_end = idx[L * k] if L * k < m_len else len(s)
            return s[i:first_end], first_end, consume_end
        continue
    return None


def collapse_repeats(text: str) -> str:
    """De-stack identical glued copies that earlier conversions flattened into one cue."""
    def once(s: str) -> str:
        out = []
        i = 0
        n = len(s)
        trusted = True
        while i < n:
            hit = _norm_period(s, i, trusted)
            if hit is not None:
                unit, _first_end, consume_end = hit
                unit_len = len(unit)
                out.append(unit)
                i = consume_end
                trusted = True
                while i < n:
                    skip = 0
                    for extra in (0, 1, 2, -1, -2):
                        L2 = unit_len + extra
                        if L2 > 0 and i + L2 <= n and _norm_seg(s[i:i + L2]) == _norm_seg(unit):
                            skip = L2
                            break
                    if skip:
                        i += skip
                    else:
                        break
            else:
                out.append(s[i])
                i += 1
                trusted = False
        return "".join(out)

    for _ in range(8):
        new = once(text)
        if new == text:
            break
        text = new
    return text


def parse_ass_time(value: str) -> Optional[float]:
    """0:01:50.10 -> 110.1 (seconds)"""
    parts = value.strip().split(":")
    if len(parts) != 3:
        return None
    try:
        return int(parts[0]) * 3600 + int(parts[1]) * 60 + float(parts[2])
    except ValueError:
        return None


def fmt_srt_time(seconds: float) -> str:
    """110.1 -> 00:01:50,100 (HH:MM:SS,mmm)"""
    if seconds < 0:
        seconds = 0
    ms = int(round(seconds * 1000))
    h, rem = divmod(ms, 3600000)
    m, rem = divmod(rem, 60000)
    s, ms = divmod(rem, 1000)
    return f"{h:02d}:{m:02d}:{s:02d},{ms:03d}"


def clean_text(text: str) -> str:
    """Clean ASS dialogue text: strip override tags, drawing modes, micro-cues."""
    if text and text[0] == "﻿":
        text = text[1:]
    parts = re.split(r"(\{[^}]*\})", text)
    drawing = False
    kept = []
    for part in parts:
        if part.startswith("{") and part.endswith("}"):
            match = re.search(r"\\p(\d+)", part)
            if match:
                drawing = match.group(1) != "0"
            continue
        if not drawing:
            kept.append(part)
    text = "".join(kept)
    text = text.replace("\\N", " ").replace("\\n", " ").replace("\\h", " ")
    text = re.sub(r"[ \t]+", " ", text).strip()
    text = strip_drawing_soup(text)
    text = collapse_repeats(text)
    text = strip_glued_m(text)
    if text and re.fullmatch(r"[\s\d.,:mlbncpMLBNCP-]+", text) and re.search(r"\d", text):
        return ""
    return text


def load_cues(ass_path: Path) -> List[Tuple[float, float, str]]:
    """Parse ASS file and return list of (start_sec, end_sec, text) cues."""
    cues = []
    try:
        with open(ass_path, encoding="utf-8", errors="replace") as handle:
            for line in handle:
                match = DIALOGUE_RE.match(line.strip())
                if not match:
                    continue
                fields = match.group(1).split(",", 9)
                if len(fields) < 10:
                    continue
                start = parse_ass_time(fields[1])
                end = parse_ass_time(fields[2])
                if start is None or end is None:
                    continue
                text = clean_text(fields[9])
                if not text:
                    continue
                cues.append([start, max(end, start), text])
    except Exception:
        pass
    return cues


def merge_micro_cues(cues: List[List]) -> List[List]:
    """Merge typewriter/karaoke micro-cues and enforce minimum duration."""
    merged = []
    for start, end, text in cues:
        if merged:
            prev = merged[-1]
            same_start = abs(start - prev[0]) < 0.005
            prev_is_fragment = (prev[1] - prev[0]) < MICRO_CUE_S
            if same_start or (prev_is_fragment and start <= prev[1] + MERGE_GAP_S):
                if text == prev[2] or (
                        len(text) >= 4 and len(prev[2]) >= 4 and text in prev[2]):
                    prev[1] = max(prev[1], end)
                    continue
                if len(prev[2]) >= 4 and len(text) >= 4 and prev[2] in text:
                    prev[2] = text
                    prev[1] = max(prev[1], end)
                    continue
                prev[1] = max(prev[1], end)
                prev[2] += text
                continue
        merged.append([start, end, text])

    for cue in merged:
        cue[2] = collapse_repeats(cue[2])
        if cue[1] - cue[0] < MIN_DURATION_S:
            cue[1] = cue[0] + MIN_DURATION_S
    return merged


def write_srt(cues: List[Tuple[float, float, str]], out_path: Path) -> bool:
    """Write cues to SRT file. Returns True on success. Owner-only permissions (0o600)."""
    try:
        if os.name == "posix":
            fd = os.open(str(out_path), os.O_CREAT | os.O_WRONLY | os.O_TRUNC, 0o600)
            with os.fdopen(fd, 'w', encoding="utf-8") as handle:
                for i, (start, end, text) in enumerate(cues, 1):
                    handle.write(f"{i}\n{fmt_srt_time(start)} --> {fmt_srt_time(end)}\n{text}\n\n")
        else:
            with open(out_path, "w", encoding="utf-8") as handle:
                for i, (start, end, text) in enumerate(cues, 1):
                    handle.write(f"{i}\n{fmt_srt_time(start)} --> {fmt_srt_time(end)}\n{text}\n\n")
        return True
    except Exception:
        return False


# ============================================================================
# ffmpeg-based conversion (preferred when available)
# ============================================================================

def find_ffmpeg() -> Optional[str]:
    """Find ffmpeg executable, preferring Jellyfin's bundled version."""
    for cand in (
        os.environ.get("JELLYFIN_FFMPEG"),
        "/usr/lib/jellyfin-ffmpeg/ffmpeg",
        "/usr/bin/ffmpeg",
        "/usr/local/bin/ffmpeg",
        "ffmpeg"
    ):
        if not cand:
            continue
        try:
            if not os.path.exists(cand) and os.path.sep in cand:
                continue
            subprocess.run([cand, "-version"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=5)
            return cand
        except Exception:
            continue
    return None


def convert_with_ffmpeg(input_path: Path, output_path: Path) -> bool:
    """Convert ASS to SRT using ffmpeg (codec=srt). Returns True on success."""
    ffmpeg = find_ffmpeg()
    if not ffmpeg:
        return False
    try:
        # -c:s srt converts to plain SRT (strips styling automatically)
        cmd = [ffmpeg, "-v", "error", "-y", "-i", str(input_path), "-c:s", "srt", str(output_path)]
        result = subprocess.run(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=60)
        return result.returncode == 0 and output_path.exists() and output_path.stat().st_size > 0
    except Exception:
        return False


# ============================================================================
# Pure-python conversion (fallback)
# ============================================================================

def convert_with_python(input_path: Path, output_path: Path) -> bool:
    """Convert ASS to SRT using pure-python parser. Returns True on success."""
    cues = load_cues(input_path)
    if not cues:
        return False
    merged = merge_micro_cues(cues)
    return write_srt(merged, output_path)


# ============================================================================
# Report mode
# ============================================================================

def analyze_ass_file(ass_path: Path) -> dict:
    """Analyze an ASS file and return metadata for reporting."""
    result = {
        "path": str(ass_path),
        "format": "ass",
        "has_styles": False,
        "playresy": None,
        "approx_font_size": None,
        "dialogue_lines": 0,
        "styles": [],
    }
    try:
        with open(ass_path, encoding="utf-8", errors="replace") as f:
            content = f.read()

        # Check for [V4+ Styles] or [V4 Styles] section
        style_section = re.search(r"\[V4\+\s*Styles\](.*?)(?:\n\[|\Z)", content, re.DOTALL | re.IGNORECASE)
        if not style_section:
            style_section = re.search(r"\[V4\s*Styles\](.*?)(?:\n\[|\Z)", content, re.DOTALL | re.IGNORECASE)

        if style_section:
            result["has_styles"] = True
            style_lines = style_section.group(1).strip().split("\n")
            for line in style_lines:
                line = line.strip()
                if line.startswith("Format:"):
                    continue
                if line.startswith("Style:"):
                    parts = line.split(",", 10)
                    if len(parts) >= 10:
                        result["styles"].append({
                            "name": parts[1].strip(),
                            "font": parts[2].strip(),
                            "size": parts[3].strip(),
                            "primary_color": parts[4].strip(),
                        })

        # Parse Script Info for PlayResY
        script_info = re.search(r"\[Script Info\](.*?)(?:\n\[|\Z)", content, re.DOTALL | re.IGNORECASE)
        if script_info:
            for line in script_info.group(1).split("\n"):
                if ":" in line:
                    key, val = line.split(":", 1)
                    if key.strip().lower() == "playresy":
                        try:
                            result["playresy"] = int(val.strip())
                        except ValueError:
                            pass

        # Count dialogue lines
        result["dialogue_lines"] = len(re.findall(r"^Dialogue:", content, re.MULTILINE))

        # Estimate font size relative to PlayResY (if available)
        if result["playresy"] and result["styles"]:
            sizes = []
            for style in result["styles"]:
                try:
                    sizes.append(int(style["size"]))
                except ValueError:
                    pass
            if sizes:
                avg_size = sum(sizes) / len(sizes)
                result["approx_font_size"] = round(avg_size / result["playresy"] * 100, 1)

    except Exception:
        pass
    return result


# ============================================================================
# Main entry points
# ============================================================================

def _set_restrictive_perms(path: Path) -> None:
    """Set owner-only (0o600) permissions on a file, best-effort on non-POSIX."""
    if os.name == "posix":
        try:
            os.chmod(path, 0o600)
        except Exception:
            pass


def backup_original(ass_path: Path) -> Path:
    """Create .ass.bak backup, using .ass.bak2 if .bak exists. Restrictive perms (0o600)."""
    bak = ass_path.with_suffix(".ass.bak")
    if bak.exists():
        bak = ass_path.with_suffix(".ass.bak2")
        if bak.exists():
            # Find next available
            n = 3
            while True:
                bak = ass_path.with_suffix(f".ass.bak{n}")
                if not bak.exists():
                    break
                n += 1
    # Create backup with owner-only permissions
    try:
        if os.name == "posix":
            fd = os.open(str(bak), os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
            with os.fdopen(fd, 'wb') as fh:
                with open(ass_path, 'rb') as src:
                    shutil.copyfileobj(src, fh)
        else:
            shutil.copy2(ass_path, bak)
            _set_restrictive_perms(bak)
    except Exception:
        shutil.copy2(ass_path, bak)
    return bak


def convert_file(input_path: Path, allowed_roots: Optional[List[str]] = None) -> Tuple[bool, str]:
    """Convert a single .ass/.ssa file to .srt. Returns (success, message).

    Path-traversal safe: resolves symlinks via os.path.realpath and verifies the
    resolved input path is within an allowed root (also resolved) when allowed_roots
    is provided.
    """
    try:
        resolved_input = input_path.resolve(strict=True)
    except (FileNotFoundError, OSError):
        return False, f"File not found or unresolvable: {input_path}"

    if allowed_roots is not None:
        resolved_roots = []
        for root in allowed_roots:
            try:
                resolved_roots.append(Path(root).resolve(strict=True))
            except (FileNotFoundError, OSError):
                continue
        input_str = str(resolved_input)
        if not any(
            input_str == str(r) or input_str.startswith(str(r) + os.sep)
            for r in resolved_roots
        ):
            return False, f"Path not under allowed roots: {input_path}"

    if input_path.suffix.lower() not in (".ass", ".ssa"):
        return False, f"Not an ASS/SSA file: {input_path}"

    output_path = input_path.with_suffix(".srt")

    # Backup original
    backup_original(input_path)

    # Try ffmpeg first
    if convert_with_ffmpeg(input_path, output_path):
        return True, f"Converted via ffmpeg: {output_path}"

    # Fall back to pure Python
    if convert_with_python(input_path, output_path):
        return True, f"Converted via pure Python: {output_path}"

    return False, f"Conversion failed: {input_path}"


def report_files(paths: List[Path]) -> None:
    """Print report for given files."""
    for p in paths:
        if not p.exists():
            print(f"{p}: NOT FOUND")
            continue
        info = analyze_ass_file(p)
        print(f"File: {info['path']}")
        print(f"  Format: {info['format']}")
        print(f"  Embedded styles: {'yes' if info['has_styles'] else 'no'}")
        if info["playresy"]:
            print(f"  PlayResY: {info['playresy']}")
        if info["approx_font_size"] is not None:
            print(f"  Approx font size (%% of PlayResY): {info['approx_font_size']}%")
        print(f"  Dialogue lines: {info['dialogue_lines']}")
        if info["styles"]:
            print(f"  Styles ({len(info['styles'])}):")
            for s in info["styles"][:5]:
                print(f"    - {s['name']}: font={s['font']}, size={s['size']}, color={s['primary_color']}")
            if len(info["styles"]) > 5:
                print(f"    ... and {len(info['styles']) - 5} more")
        print()


def main():
    parser = argparse.ArgumentParser(description="Convert styled .ass/.ssa subtitles to plain .srt")
    subparsers = parser.add_subparsers(dest="mode", required=True)

    convert_parser = subparsers.add_parser("convert", help="Convert .ass files to .srt")
    convert_parser.add_argument("files", nargs="+", help=".ass/.ssa files to convert")

    report_parser = subparsers.add_parser("report", help="Report on .ass files")
    report_parser.add_argument("files", nargs="+", help=".ass/.ssa files to report on")

    args = parser.parse_args()

    paths = [Path(f) for f in args.files]

    if args.mode == "report":
        report_files(paths)
        return 0

    if args.mode == "convert":
        failed = []
        for p in paths:
            ok, msg = convert_file(p)
            print(msg)
            if not ok:
                failed.append(str(p))
        if failed:
            print(f"\nFailed ({len(failed)}): {', '.join(failed)}", file=sys.stderr)
            return 1
        return 0

    return 2


if __name__ == "__main__":
    sys.exit(main())