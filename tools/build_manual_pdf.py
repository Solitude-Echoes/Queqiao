#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Build the PDF manual from the Markdown source.

    python tools\\build_manual_pdf.py
    python tools\\build_manual_pdf.py --src docs\\Queqiao-UserGuide-zh-CN.md --out docs\\Queqiao-UserGuide-zh-CN.pdf

The Markdown file is the single source of truth; this script understands the subset
the manual uses (headings, paragraphs, lists, pipe tables, fenced code, images with a
caption, callouts written as block quotes, bold / code / links).

Dependencies: reportlab, Pillow. Fonts come from the system (Microsoft YaHei and
Consolas on Windows) and are embedded as subsets; nothing is downloaded.
"""
import argparse
import io
import itertools
import os
import re
import sys

from PIL import Image as PILImage
from reportlab.lib import colors
from reportlab.lib.colors import HexColor
from reportlab.lib.enums import TA_CENTER, TA_LEFT, TA_RIGHT
from reportlab.lib.pagesizes import A4
from reportlab.lib.styles import ParagraphStyle
from reportlab.lib.units import cm
from reportlab.pdfbase import pdfmetrics
from reportlab.pdfbase.pdfmetrics import registerFontFamily, stringWidth
from reportlab.pdfbase.ttfonts import TTFont
from reportlab.platypus import (BaseDocTemplate, CondPageBreak, Frame, Image, KeepTogether,
                                NextPageTemplate, PageBreak, PageTemplate, Paragraph, Spacer,
                                Table, TableStyle)
from reportlab.platypus.tableofcontents import TableOfContents

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

# ━━ Cascade Palette (generated with the PDF skill's palette tool; do not pick colours by hand) ━━
PAGE_BG = HexColor('#f6f6f5')
SECTION_BG = HexColor('#f1f1f0')
CARD_BG = HexColor('#eae9e4')
TABLE_STRIPE = HexColor('#f4f4f2')
HEADER_FILL = HexColor('#695e3e')
COVER_BLOCK = HexColor('#887b56')
BORDER = HexColor('#cdc8b9')
ICON = HexColor('#887846')
ACCENT = HexColor('#297188')
TEXT = HexColor('#191917')
TEXT_MUTED = HexColor('#78766f')
SEM_SUCCESS = HexColor('#457b57')
SEM_WARNING = HexColor('#9b7c3f')
SEM_ERROR = HexColor('#a65e58')
SEM_INFO = HexColor('#4e79a4')

# ━━ Fonts ━━
FONT_DIRS = [
    os.path.join(os.environ.get('SystemRoot', r'C:\Windows'), 'Fonts'),
    '/usr/share/fonts/truetype/microsoft', '/usr/share/fonts/opentype/noto', '/usr/share/fonts/truetype',
    '/usr/share/fonts', '/System/Library/Fonts', os.path.expanduser('~/.fonts'),
]
# (regular, bold or None, index inside a .ttc collection or None); the first embeddable pair wins
CJK_FONTS = [('msyh.ttc', 'msyhbd.ttc', 0), ('msyh.ttf', 'msyhbd.ttf', None), ('Deng.ttf', 'Dengb.ttf', None),
             ('simhei.ttf', None, None), ('NotoSansCJK-Regular.ttc', 'NotoSansCJK-Bold.ttc', 0)]
MONO_FONTS = [('consola.ttf', 'consolab.ttf', None), ('DejaVuSansMono.ttf', 'DejaVuSansMono-Bold.ttf', None)]

MONO = None       # registered name of the monospace font (None: fall back to the body font)
BOLD = 'Body'     # registered name of the bold body font


def _load(name, path, index):
    try:
        pdfmetrics.registerFont(TTFont(name, path, subfontIndex=index) if index is not None else TTFont(name, path))
        return True
    except Exception:
        return False     # CFF outlines (most .otf files) cannot be embedded by ReportLab


def _register(name, candidate):
    regular, bold, index = candidate
    for d in FONT_DIRS:
        path = os.path.join(d, regular)
        if os.path.exists(path) and _load(name, path, index):
            family_bold = name
            if bold and os.path.exists(os.path.join(d, bold)) and _load(name + '-Bold', os.path.join(d, bold), index):
                family_bold = name + '-Bold'
            registerFontFamily(name, normal=name, bold=family_bold, italic=name, boldItalic=family_bold)
            return family_bold
    return None


def setup_fonts():
    global MONO, BOLD
    for candidate in CJK_FONTS:
        BOLD = _register('Body', candidate)
        if BOLD:
            break
    else:
        sys.exit('No usable CJK font found. Install Microsoft YaHei, DengXian, SimHei or Noto Sans CJK first.')
    for candidate in MONO_FONTS:
        if _register('Mono', candidate):
            MONO = 'Mono'
            break


def has_glyph(font_name, ch):
    return ord(ch) < 32 or ord(ch) in pdfmetrics.getFont(font_name).face.charToGlyph


_TAG = re.compile(r'(<[^>]+>)')


def fallback(text, base):
    """Code blocks use the monospace font, which has no Chinese glyphs: route those characters to the body font."""
    if MONO is None or base != MONO:
        return text
    out = []
    for part in _TAG.split(text):
        if not part:
            continue
        if part.startswith('<'):
            out.append(part)
            continue
        run_font, run = None, []
        for ch in part:
            font = base if has_glyph(base, ch) else ('Body' if has_glyph('Body', ch) else base)
            if run and font != run_font:
                out.append(''.join(run) if run_font == base else '<font name="Body">%s</font>' % ''.join(run))
                run = []
            run_font, run = font, run + [ch]
        if run:
            out.append(''.join(run) if run_font == base else '<font name="Body">%s</font>' % ''.join(run))
    return ''.join(out)


def esc(s):
    return s.replace('&', '&').replace('<', '<').replace('>', '>')


def _link(url, label):
    return '<link href="%s" color="#297188">%s</link>' % (esc(url), label)


# code span | bare URL | [label](url) | **bold** | *italic*
_INLINE = re.compile(
    r'(?P<code>`[^`]+`)'
    r'|(?P<url><https?://[^>\s]+>)'
    r'|(?P<link>\[[^\]]+\]\([^)\s]+\))'
    r'|(?P<b>\*\*(?:[^*]|\*(?!\*))+?\*\*)'
    r'|(?P<i>(?<![\w*])\*(?!\s)[^*\n]+?\*(?![\w*]))')


def inline(text, code_size=None):
    """Markdown inline markup -> ReportLab paragraph markup."""
    size = '' if code_size is None else ' size="%.1f"' % code_size
    out, pos = [], 0
    for m in _INLINE.finditer(text):
        out.append(esc(text[pos:m.start()]))
        kind, value = m.lastgroup, m.group()
        if kind == 'code':
            out.append('<font name="%s"%s>%s</font>' % (MONO or 'Body', size, esc(value[1:-1])))
        elif kind == 'url':
            out.append(_link(value[1:-1], esc(value[1:-1])))
        elif kind == 'link':
            label, url = value[1:-1].split('](', 1)
            out.append(_link(url, inline(label, code_size)))
        elif kind == 'b':
            out.append('<b>' + inline(value[2:-2], code_size) + '</b>')
        else:
            out.append('<i>' + inline(value[1:-1], code_size) + '</i>')
        pos = m.end()
    out.append(esc(text[pos:]))
    return ''.join(out)


def plain(text):
    """Heading text without markup (for the table of contents and PDF outline)."""
    text = re.sub(r'\[([^\]]+)\]\([^)]+\)', r'\1', text)
    return text.replace('**', '').replace('`', '').replace('*', '')


def _is_cjk(ch):
    return '⺀' <= ch <= '鿿' or '＀' <= ch <= '￯' or '　' <= ch <= '〿'


def _join(lines):
    """Join hard-wrapped lines: no space between CJK characters, one space between Latin words."""
    out = lines[0].strip()
    for line in lines[1:]:
        line = line.strip()
        if not line:
            continue
        glue = '' if (out and _is_cjk(out[-1])) or _is_cjk(line[0]) else ' '
        out += glue + line
    return out


_ITEM = re.compile(r'^\s*([-*+]|\d+[.)])\s+(.*)$')
_IMAGE = re.compile(r'^!\[([^\]]*)\]\(([^)]+)\)\s*(\{[^}]*\})?\s*$')


def _starts_block(line):
    s = line.strip()
    return (not s or s.startswith(('#', '|', '>', '```')) or bool(_ITEM.match(line))
            or bool(_IMAGE.match(s)) or bool(re.match(r'^(-{3,}|\*{3,})$', s)))


def _cells(row):
    """`| a | b |` -> ['a', 'b']; `\\|` is a literal pipe."""
    body = row[1:-1] if row.endswith('|') else row[1:]
    return [c.strip().replace('\\|', '|') for c in re.split(r'(?<!\\)\|', body)]


def parse_markdown(text):
    """Markdown subset -> (front matter dict, list of block dicts)."""
    meta, lines = {}, text.lstrip('﻿').split('\n')
    if lines and lines[0].strip() == '---':
        end = next(i for i in range(1, len(lines)) if lines[i].strip() == '---')
        for raw in lines[1:end]:
            if ':' in raw:
                k, v = raw.split(':', 1)
                meta[k.strip()] = v.strip()
        lines = lines[end + 1:]

    blocks, i = [], 0
    while i < len(lines):
        line, s = lines[i], lines[i].strip()
        if not s:
            i += 1
            continue
        if s.startswith('```'):
            code, j = [], i + 1
            while j < len(lines) and not lines[j].strip().startswith('```'):
                code.append(lines[j].rstrip())
                j += 1
            blocks.append({'t': 'code', 'lines': code})
            i = j + 1
            continue
        m = re.match(r'^(#{1,4})\s+(.*)$', s)
        if m:
            blocks.append({'t': 'h', 'level': len(m.group(1)), 'text': m.group(2).strip()})
            i += 1
            continue
        if s.startswith('|'):
            rows = []
            while i < len(lines) and lines[i].strip().startswith('|'):
                rows.append(_cells(lines[i].strip()))
                i += 1
            align = ['L'] * max(len(r) for r in rows)
            if len(rows) > 1 and all(set(c.replace(':', '').strip()) <= {'-'} for c in rows[1] if c):
                align = [('C' if c.startswith(':') and c.endswith(':') else 'R' if c.endswith(':') else 'L') for c in rows[1]]
                rows = [rows[0]] + rows[2:]
            blocks.append({'t': 'table', 'rows': rows, 'align': align})
            continue
        if s.startswith('>'):
            quote = []
            while i < len(lines) and lines[i].strip().startswith('>'):
                quote.append(lines[i].strip()[1:].strip())
                i += 1
            blocks.append({'t': 'quote', 'lines': quote})
            continue
        if _ITEM.match(line):
            ordered = line.strip()[0].isdigit()
            items = []
            while i < len(lines):
                mm = _ITEM.match(lines[i])
                if not mm or mm.group(1)[0].isdigit() != ordered:
                    break
                items.append(mm.group(2).strip())
                i += 1
            blocks.append({'t': 'ol' if ordered else 'ul', 'items': items})
            continue
        m = _IMAGE.match(s)
        if m:
            blocks.append({'t': 'img', 'caption': m.group(1), 'path': m.group(2), 'opts': m.group(3) or ''})
            i += 1
            continue
        if re.match(r'^(-{3,}|\*{3,})$', s):
            blocks.append({'t': 'hr'})
            i += 1
            continue
        para = []
        while i < len(lines) and not _starts_block(lines[i]):
            para.append(lines[i])
            i += 1
        blocks.append({'t': 'p', 'text': _join(para)})
    return meta, blocks


# ━━ Styles ━━
MARGIN_X, MARGIN_TOP, MARGIN_BOTTOM = 1.5 * cm, 2.1 * cm, 1.9 * cm
PAGE_W, PAGE_H = A4
FRAME_W = PAGE_W - 2 * MARGIN_X
S = {}


def make_styles():
    S['body'] = ParagraphStyle('body', fontName='Body', fontSize=10.5, leading=17.5, textColor=TEXT, wordWrap='CJK', spaceAfter=7)
    S['h1'] = ParagraphStyle('h1', fontName='Body', fontSize=19, leading=26, textColor=HEADER_FILL, wordWrap='CJK', spaceBefore=4, spaceAfter=5)
    S['h2'] = ParagraphStyle('h2', fontName='Body', fontSize=14, leading=21, textColor=TEXT, wordWrap='CJK', spaceBefore=15, spaceAfter=6)
    S['h3'] = ParagraphStyle('h3', fontName='Body', fontSize=11.5, leading=17, textColor=COVER_BLOCK, wordWrap='CJK', spaceBefore=11, spaceAfter=4)
    S['ul'] = ParagraphStyle('ul', parent=S['body'], leftIndent=15, bulletIndent=3, spaceAfter=3, bulletColor=COVER_BLOCK, bulletFontName='Body')
    S['ol'] = ParagraphStyle('ol', parent=S['body'], leftIndent=20, bulletIndent=3, spaceAfter=3, bulletFontName='Body')
    S['caption'] = ParagraphStyle('caption', fontName='Body', fontSize=8.8, leading=13, textColor=TEXT_MUTED, alignment=TA_CENTER, wordWrap='CJK', spaceBefore=5, spaceAfter=13)
    S['cell'] = ParagraphStyle('cell', fontName='Body', fontSize=9, leading=13.5, textColor=TEXT, wordWrap='CJK')
    S['th'] = ParagraphStyle('th', fontName='Body', fontSize=9, leading=13.5, textColor=colors.white, wordWrap='CJK', alignment=TA_CENTER)
    S['code'] = ParagraphStyle('code', fontName=MONO or 'Body', fontSize=8.8, leading=13.5, textColor=TEXT)
    S['callout'] = ParagraphStyle('callout', fontName='Body', fontSize=10, leading=16.5, textColor=TEXT, wordWrap='CJK')
    S['toc_title'] = ParagraphStyle('toct', fontName='Body', fontSize=19, leading=26, textColor=HEADER_FILL, spaceAfter=12)
    S['cover_summary'] = ParagraphStyle('csum', fontName='Body', fontSize=12, leading=21, textColor=TEXT_MUTED, wordWrap='CJK')


# ━━ Blocks -> flowables ━━

_COUNTER = itertools.count()


def _heading(block):
    level = block['level']
    if level > 3:
        return [Paragraph('<b>%s</b>' % inline(block['text']), S['h3'])]
    key = 'h_%d' % next(_COUNTER)
    p = Paragraph('<a name="%s"/><b>%s</b>' % (key, inline(block['text'])), S['h%d' % level])
    p._toc = (level - 1, plain(block['text']), key)
    out = [CondPageBreak(PAGE_H * 0.2)] if level == 1 else []
    return out + [p]


def _list(block):
    ordered = block['t'] == 'ol'
    out = []
    for n, item in enumerate(block['items'], 1):
        style = S['ol'] if ordered else S['ul']
        out.append(Paragraph(inline(item), style, bulletText=('%d.' % n) if ordered else '•'))
    out.append(Spacer(1, 5))
    return out


def _units(s):
    return sum(2 if ord(ch) > 0x2e7f else 1 for ch in plain(s))


_TOKEN = re.compile(r'`[^`]+`|[A-Za-z0-9][A-Za-z0-9._\-]*')


def _widest(cell):
    """Width of the longest code span or Latin word: a column must be at least this wide."""
    widest = 0.0
    for tok in _TOKEN.findall(cell):
        code = tok.startswith('`')
        widest = max(widest, stringWidth(tok[1:-1] if code else tok, (MONO or 'Body') if code else 'Body', 9))
    return widest


def _oneline(cell):
    """Width of the cell when it is not wrapped at all (odd backtick-separated parts are code spans)."""
    total = 0.0
    for i, part in enumerate(cell.split('`')):
        total += stringWidth(part, MONO or 'Body', 9) if i % 2 else stringWidth(plain(part), 'Body', 9)
    return total


def _table(block, width):
    rows = [r + [''] * (len(block['align']) - len(r)) for r in block['rows']]
    natural, floors = [], []
    for j in range(len(rows[0])):
        token = max(_widest(r[j]) for r in rows)
        whole = max(_oneline(r[j]) for r in rows)
        short = whole <= width * 0.4                # a short column is kept on one line
        natural.append(max(whole if short else 0, token, max(_units(r[j]) for r in rows) * 4.6) + 16)
        floors.append(max(50.0, (whole if short else token) + 16))
    widths, total = list(natural), sum(natural)
    # too wide: shrink the wide columns first (never below the longest unbreakable token); too narrow: stretch
    if total > width:
        spare = sum(w - f for w, f in zip(widths, floors))
        widths = [w - (total - width) * (w - f) / spare for w, f in zip(widths, floors)] if spare > 0 else [w * width / total for w in widths]
    elif total < width * 0.9:
        widths = [w * width * 0.94 / total for w in widths]
    align = {'L': TA_LEFT, 'C': TA_CENTER, 'R': TA_RIGHT}
    data = []
    for i, r in enumerate(rows):
        style = S['th'] if i == 0 else S['cell']
        cells = []
        for j, cell in enumerate(r):
            st = style if i == 0 and block['align'][j] != 'R' else ParagraphStyle('c%s%s' % (i, j), parent=style, alignment=align[block['align'][j]])
            cells.append(Paragraph(('<b>%s</b>' % inline(cell)) if i == 0 else inline(cell), st))
        data.append(cells)
    t = Table(data, colWidths=widths, repeatRows=1, hAlign='CENTER')
    t.setStyle(TableStyle([
        ('BACKGROUND', (0, 0), (-1, 0), HEADER_FILL),
        ('ROWBACKGROUNDS', (0, 1), (-1, -1), [colors.white, TABLE_STRIPE]),
        ('LINEBELOW', (0, -1), (-1, -1), 0.8, HEADER_FILL),
        ('VALIGN', (0, 0), (-1, -1), 'MIDDLE' if len(rows[0]) > 3 else 'TOP'),
        ('LEFTPADDING', (0, 0), (-1, -1), 7), ('RIGHTPADDING', (0, 0), (-1, -1), 7),
        ('TOPPADDING', (0, 0), (-1, -1), 5), ('BOTTOMPADDING', (0, 0), (-1, -1), 5),
    ]))
    return [Spacer(1, 4), t, Spacer(1, 12)]


def _code(block, width):
    lines = []
    for line in block['lines']:
        indent = ' ' * (len(line) - len(line.lstrip(' ')))
        lines.append(indent + fallback(esc(line.strip()), MONO or 'Body').replace('\t', '    '))
    t = Table([[Paragraph('<br/>'.join(lines), S['code'])]], colWidths=[width], hAlign='CENTER')
    t.setStyle(TableStyle([
        ('BACKGROUND', (0, 0), (-1, -1), SECTION_BG),
        ('LINEBEFORE', (0, 0), (0, -1), 2, ACCENT),
        ('LEFTPADDING', (0, 0), (-1, -1), 10), ('RIGHTPADDING', (0, 0), (-1, -1), 10),
        ('TOPPADDING', (0, 0), (-1, -1), 8), ('BOTTOMPADDING', (0, 0), (-1, -1), 8),
    ]))
    return [Spacer(1, 3), t, Spacer(1, 12)]


def _quote(block, width):
    paras, current = [], []
    for line in block['lines']:
        if line:
            current.append(line)
        elif current:
            paras.append(_join(current))
            current = []
    if current:
        paras.append(_join(current))
    kind = {'提示': SEM_INFO, '注意': SEM_WARNING, '警告': SEM_ERROR}
    bar = next((color for label, color in kind.items() if paras and paras[0].startswith('**' + label)), ACCENT)
    cell = [Paragraph(inline(p), S['callout']) for p in paras]
    t = Table([[cell]], colWidths=[width], hAlign='CENTER')
    t.setStyle(TableStyle([
        ('BACKGROUND', (0, 0), (-1, -1), PAGE_BG),
        ('LINEBEFORE', (0, 0), (0, -1), 3, bar),
        ('LEFTPADDING', (0, 0), (-1, -1), 12), ('RIGHTPADDING', (0, 0), (-1, -1), 12),
        ('TOPPADDING', (0, 0), (-1, -1), 9), ('BOTTOMPADDING', (0, 0), (-1, -1), 9),
    ]))
    return [Spacer(1, 4), t, Spacer(1, 12)]


def _image(block, base_dir, width):
    path = os.path.normpath(os.path.join(base_dir, block['path']))
    iw, ih = PILImage.open(path).size
    m = re.search(r'w=(\d+)', block['opts'])
    ratio = min((min(width, float(m.group(1))) if m else width) / iw, PAGE_H * 0.62 / ih)
    img = Image(path, width=iw * ratio, height=ih * ratio)
    img.hAlign = 'CENTER'
    cap = Paragraph(inline(block['caption']), S['caption'])
    return [KeepTogether([img, cap])]


def flowables(blocks, base_dir, width):
    """Turn blocks into flowables. A heading, or a sentence that ends with a colon introducing what
    follows, is kept on the same page as the first block after it."""
    out, pending = [], []
    for b in blocks:
        if b['t'] == 'h':
            flow = _heading(b)
            if isinstance(flow[0], CondPageBreak):
                out.append(flow[0])
                flow = flow[1:]
            pending += flow
            continue
        if b['t'] in ('ul', 'ol'):
            flow = _list(b)
        elif b['t'] == 'table':
            flow = _table(b, width)
        elif b['t'] == 'code':
            flow = _code(b, width)
        elif b['t'] == 'quote':
            flow = _quote(b, width)
        elif b['t'] == 'img':
            flow = _image(b, base_dir, width)
        elif b['t'] == 'hr':
            flow = [Spacer(1, 6)]
        else:
            flow = [Paragraph(inline(b['text']), S['body'])]
            if b['text'].rstrip().endswith(('：', ':')):
                pending += flow
                continue
        if not flow:
            continue
        # tables and code blocks start with a spacer: keep that outside, judge the real first flowable
        first = next((idx for idx, f in enumerate(flow) if not isinstance(f, Spacer)), len(flow) - 1)
        # an image is capped at 62% of the page, so a heading can always travel with it to the next page
        limit = PAGE_H * 0.8 if b['t'] == 'img' else PAGE_H * 0.45
        try:
            fits = flow[first].wrap(width, PAGE_H)[1] <= limit
        except Exception:
            fits = False
        out += flow[:first]
        if pending and fits:
            out.append(KeepTogether(pending + [flow[first]]))
            out += flow[first + 1:]
        else:
            out += pending + flow[first:]
        pending = []
    return out + pending


# ━━ Document: cover page, running header / footer, table of contents, PDF outline ━━

META = {}


# ━━ CJK line breaking ━━
# ReportLab's own rules still start lines with full-width punctuation, leave opening brackets at the end
# of a line and cut Latin words in two. Replace the two routines it calls with one shared breaker.

def install_cjk_breaking():
    import reportlab.platypus.paragraph as P
    from reportlab.lib.textsplit import ALL_CANNOT_START
    cannot_start = ALL_CANNOT_START + '，；：！？）》」』】、。'
    cannot_end = '（《「『【'
    word = re.compile(r'[A-Za-z0-9._\-]')

    def width(u, max_width):
        w = u.width
        if hasattr(w, 'normalizedValue'):
            w._normalizer = max_width
            w = w.normalizedValue(max_width)
        return w

    def break_pos(U, start, i):
        """U[start:i] overflows at U[i-1]: return where the line may end (exclusive)."""
        k = i - 1 if i - 1 > start else i
        while k - 1 > start:
            if k < len(U) and U[k] in cannot_start:      # the next line must not start with punctuation
                k -= 1
            elif U[k - 1] in cannot_end:                 # this line must not end with an opening bracket
                k -= 1
            elif k < len(U) and word.match(U[k - 1]) and word.match(U[k]):
                j = k - 1                                 # inside a Latin word: break in front of the word
                while j > start and word.match(U[j - 1]):
                    j -= 1
                if j == start:
                    break                                 # the word alone is longer than the line
                k = j
            else:
                break
        return k

    def pieces(U, maxWidths):
        """Split units into lines: (start, end, used width, hard line break)."""
        out, i, start, used = [], 0, 0, 0.0
        max_width = maxWidths[0]
        while i < len(U):
            u = U[i]
            i += 1
            used += width(u, max_width)
            hard = hasattr(getattr(u, 'frag', None), 'lineBreak')
            if (used > max_width + P._FUZZ and used > 0) or hard:
                k = i if hard else break_pos(U, start, i)
                trailing = 0
                while trailing < k - start and U[k - 1 - trailing] == ' ':
                    trailing += 1
                body = U[start:k - trailing] if trailing else U[start:k]
                out.append((start, k, sum(width(u, max_width) for u in body), hard))
                max_width = maxWidths[min(len(out), len(maxWidths) - 1)]
                used = sum(width(u, max_width) for u in U[k:i])
                start = k
        if start < len(U):
            out.append((start, len(U), sum(width(u, max_width) for u in U[start:]), False))
        return out

    def cjkFragSplit(frags, maxWidths, calcBounds, encoding='utf8'):
        U = []
        for f in frags:
            text = f.text
            if P.isBytes(text):
                text = text.decode(encoding)
            if text:
                U.extend(P.cjkU(t, f, encoding) for t in text)
            else:
                U.append(P.cjkU(text, f, encoding))
        lines = []
        for n, (a, b, used, hard) in enumerate(pieces(U, maxWidths)):
            w = maxWidths[min(n, len(maxWidths) - 1)]
            lines.append(P.makeCJKParaLine(U[a:b], w, used, w - used, hard, calcBounds))
        return P.ParaLines(kind=1, lines=lines)

    class Unit(str):
        def __new__(cls, ch, w):
            s = str.__new__(cls, ch)
            s.width = w
            return s

    def wordSplit(text, maxWidths, fontName, fontSize, encoding='utf8'):
        U = [Unit(ch, stringWidth(ch, fontName, fontSize)) for ch in text]
        return [(maxWidths[min(n, len(maxWidths) - 1)] - used, ''.join(U[a:b]))
                for n, (a, b, used, hard) in enumerate(pieces(U, maxWidths))]

    try:
        P.cjkFragSplit = cjkFragSplit
        P.wordSplit = wordSplit
    except Exception:
        pass     # a different ReportLab: keep its own breaking rules


def _text(c, s, x, y, size, color, bold=False, charspace=0.0):
    c.setFont(BOLD if bold else 'Body', size)
    c.setFillColor(color)
    t = c.beginText(x, y)
    t.setCharSpace(charspace)
    t.textOut(s)
    c.drawText(t)


def draw_cover(c, doc):
    c.saveState()
    c.setFillColor(PAGE_BG)
    c.rect(0, 0, PAGE_W, PAGE_H, stroke=0, fill=1)
    # kicker with a short accent bar
    c.setFillColor(ACCENT)
    c.rect(MARGIN_X, PAGE_H - 3.3 * cm, 1.0 * cm, 0.12 * cm, stroke=0, fill=1)
    _text(c, META.get('kicker', 'OPEN SOURCE'), MARGIN_X + 1.4 * cm, PAGE_H - 3.3 * cm - 2, 9, TEXT_MUTED, charspace=2.2)
    # hero: CJK name + Latin name, rule, subtitle
    y = PAGE_H * 0.62
    _text(c, META.get('hero', ''), MARGIN_X, y, 64, HEADER_FILL, bold=True)
    c.setStrokeColor(COVER_BLOCK)
    c.setLineWidth(1.2)
    c.line(MARGIN_X, y - 20, MARGIN_X + 4.4 * cm, y - 20)
    _text(c, META['subtitle'], MARGIN_X, y - 48, 17, TEXT)
    # summary
    p = Paragraph(esc(META.get('summary', '')), S['cover_summary'])
    w, h = p.wrap(PAGE_W * 0.68, PAGE_H)
    p.drawOn(c, MARGIN_X, y - 76 - h)
    # meta block
    base = 4.3 * cm
    c.setStrokeColor(BORDER)
    c.setLineWidth(0.6)
    c.line(MARGIN_X, base + 36, PAGE_W - MARGIN_X, base + 36)
    _text(c, '版本 %s    %s' % (META.get('version', ''), META.get('date', '')), MARGIN_X, base + 18, 11, TEXT)
    _text(c, META.get('author', ''), MARGIN_X, base - 2, 11, TEXT)
    _text(c, META.get('license', ''), PAGE_W - MARGIN_X - stringWidth(META.get('license', ''), 'Body', 11), base - 2, 11, TEXT_MUTED)
    c.restoreState()


def draw_header_footer(c, doc):
    c.saveState()
    c.setStrokeColor(BORDER)
    c.setLineWidth(0.6)
    c.line(MARGIN_X, PAGE_H - MARGIN_TOP + 24, PAGE_W - MARGIN_X, PAGE_H - MARGIN_TOP + 24)
    c.line(MARGIN_X, MARGIN_BOTTOM - 20, PAGE_W - MARGIN_X, MARGIN_BOTTOM - 20)
    c.setFont('Body', 8)
    c.setFillColor(TEXT_MUTED)
    c.drawString(MARGIN_X, PAGE_H - MARGIN_TOP + 29, META['title'])
    c.drawRightString(PAGE_W - MARGIN_X, PAGE_H - MARGIN_TOP + 29, '版本 ' + META.get('version', ''))
    c.drawString(MARGIN_X, MARGIN_BOTTOM - 32, META.get('license', ''))
    c.drawRightString(PAGE_W - MARGIN_X, MARGIN_BOTTOM - 32, '第 %d 页' % (doc.page - 1))   # the cover is not numbered
    c.restoreState()


class Manual(BaseDocTemplate):
    def __init__(self, path, meta):
        BaseDocTemplate.__init__(self, path, pagesize=A4, leftMargin=MARGIN_X, rightMargin=MARGIN_X,
                                 topMargin=MARGIN_TOP, bottomMargin=MARGIN_BOTTOM,
                                 title=meta['title'], author=meta.get('author', ''),
                                 subject=meta.get('subtitle', ''), creator='build_manual_pdf.py',
                                 keywords=meta.get('keywords', ''))
        full = Frame(0, 0, PAGE_W, PAGE_H, leftPadding=0, rightPadding=0, topPadding=0, bottomPadding=0)
        body = Frame(MARGIN_X, MARGIN_BOTTOM, FRAME_W, PAGE_H - MARGIN_TOP - MARGIN_BOTTOM,
                     leftPadding=0, rightPadding=0, topPadding=0, bottomPadding=0)
        self.addPageTemplates([
            PageTemplate(id='cover', frames=[full], onPage=draw_cover),
            PageTemplate(id='body', frames=[body], onPage=draw_header_footer),
        ])

    def afterFlowable(self, flowable):
        toc = getattr(flowable, '_toc', None)
        if toc:
            level, text, key = toc
            self.notify('TOCEntry', (level, text, self.page, key))
            self.canv.bookmarkPage(key)
            self.canv.addOutlineEntry(text, key, level=level, closed=False)


def build(src, out):
    global META
    with io.open(src, encoding='utf-8') as fh:
        META, blocks = parse_markdown(fh.read())
    setup_fonts()
    install_cjk_breaking()
    make_styles()
    toc = TableOfContents()
    toc.levelStyles = [
        ParagraphStyle('toc0', fontName='Body', fontSize=10, leading=16, leftIndent=0, textColor=TEXT, spaceBefore=5),
        ParagraphStyle('toc1', fontName='Body', fontSize=9, leading=12.4, leftIndent=18, textColor=TEXT),
        ParagraphStyle('toc2', fontName='Body', fontSize=9, leading=12.4, leftIndent=36, textColor=TEXT_MUTED),
    ]
    toc.dotsMinLevel = 0
    # no cell padding, so that the whole table of contents fits on one page
    toc.tableStyle = TableStyle([
        ('VALIGN', (0, 0), (-1, -1), 'TOP'),
        ('LEFTPADDING', (0, 0), (-1, -1), 0), ('RIGHTPADDING', (0, 0), (-1, -1), 0),
        ('TOPPADDING', (0, 0), (-1, -1), 0), ('BOTTOMPADDING', (0, 0), (-1, -1), 0),
    ])
    story = [NextPageTemplate('body'), PageBreak(), Paragraph('<b>目录</b>', S['toc_title']), toc, PageBreak()]
    story += flowables(blocks, os.path.dirname(os.path.abspath(src)), FRAME_W)
    doc = Manual(out, META)
    doc.multiBuild(story)
    try:
        from pypdf import PdfReader
        pages = len(PdfReader(out).pages)
    except Exception:
        pages = '?'
    print('wrote %s (%d pages, %d bytes)' % (out, pages, os.path.getsize(out)))


def main(argv=None):
    ap = argparse.ArgumentParser(description='Build the Queqiao manual PDF from Markdown.')
    ap.add_argument('--src', default=os.path.join(ROOT, 'docs', 'Queqiao-UserGuide-zh-CN.md'))
    ap.add_argument('--out', default=os.path.join(ROOT, 'docs', 'Queqiao-UserGuide-zh-CN.pdf'))
    args = ap.parse_args(argv)
    build(args.src, args.out)


if __name__ == '__main__':
    main()
