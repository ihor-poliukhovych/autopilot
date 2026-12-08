"""Builds one mockup file per page: the real screenshot, and the same screenshot with patches only where buttons change.
Run: python build.py <folder with before-*.jpg>"""
import sys, os, re, html
from PIL import Image

D = sys.argv[1]
FONT = '../../../src/Autopilot.Web/wwwroot/fonts/'

PAGES = [  # file, nav label
    ('page-task.html', 'Task tab'), ('page-pipeline.html', 'Pipeline tab'), ('page-diff.html', 'System diff tab'),
    ('page-tasks.html', 'Tasks list'), ('page-inbox.html', 'Inbox'), ('page-pool.html', 'Pool'),
    ('page-automations.html', 'Automations'), ('page-knowledge.html', 'Knowledge'), ('page-decisions.html', 'Decisions'),
    ('page-settings.html', 'Settings'),
]

CSS = """
@font-face { font-family: "Sep"; src: local("Segoe UI"), local("Arial"); font-weight: 100 900; unicode-range: U+0060, U+00A8, U+00B4, U+00B7; }
@font-face { font-family: "Overpass"; src: local("Overpass"), url("FONToverpass-latin.woff2") format("woff2"); font-weight: 400 800; }
@font-face { font-family: "Overpass Mono"; src: local("Overpass Mono"), url("FONToverpass-mono-latin.woff2") format("woff2"); font-weight: 400 600; }
:root { --page:#1e1e1e; --surface:#252423; --raised:#2d2c2b; --line:#3b3a39; --line-soft:#323130; --text:#f3f2f1; --muted:#c8c6c4; --faint:#a19f9d;
  --blue:#4fa3e3; --link:#4fa3e3; --green:#54b054; --amber:#f1a940; --red:#e05a52; --violet:#b4a0e5; --sel:rgba(79,163,227,.10);
  --sans: Sep, Overpass, "Segoe UI", system-ui, sans-serif; --mono: "Overpass Mono", Consolas, monospace; color-scheme: dark; }
* { box-sizing: border-box; }
body { margin: 0; background: #141414; color: var(--text); font: 14px/1.5 var(--sans); }
.wrap { max-width: 1440px; margin: 0 auto; padding: 0 20px 80px; }
.toc { position: sticky; top: 0; z-index: 20; background: #141414; display: flex; gap: 16px; flex-wrap: wrap; padding: 10px 0; border-bottom: 1px solid var(--line); font-size: 13px; }
.toc a { color: var(--muted); text-decoration: none; font-weight: 600; } .toc a.on { color: var(--text); border-bottom: 2px solid var(--blue); } .toc a.hub { color: var(--link); }
h1 { font-size: 22px; margin: 22px 0 6px; font-weight: 800; }
h2 { font-size: 19px; margin: 44px 0 8px; font-weight: 800; }
p.lead { color: var(--muted); margin: 0 0 8px; max-width: 1050px; }
.cap { font: 700 12px/1 var(--sans); letter-spacing: .08em; text-transform: uppercase; margin: 22px 0 8px; color: var(--faint); }
.cap.after { color: var(--green); }
/* a screenshot frame: 1400x900 drawn at true size, scaled as one piece to the column */
.shot { position: relative; width: 100%; overflow: hidden; border: 1px solid var(--line); border-radius: 6px; }
.sc { position: absolute; left: 0; top: 0; width: 1400px; height: 900px; transform-origin: 0 0; }
.sc > img { position: absolute; left: 0; top: 0; width: 1400px; height: 900px; }
.pt { position: absolute; display: flex; align-items: center; gap: 8px; font: 13px/1.3 var(--sans); color: var(--text); }
.pt.r { justify-content: flex-end; } .pt.c { justify-content: center; }
.pt.hl { outline: 2px dashed rgba(255,59,141,.75); outline-offset: 2px; }
.mk { position: absolute; transform: translate(-50%,-50%); width: 24px; height: 24px; border-radius: 50%; background: #ff3b8d; color: #fff; font: 800 13px/24px var(--sans); text-align: center; box-shadow: 0 0 0 3px rgba(255,59,141,.35); z-index: 5; }
.mi { display: inline-block; flex: none; width: 22px; height: 22px; border-radius: 50%; background: #ff3b8d; color: #fff; font: 800 12px/22px var(--sans); text-align: center; }
/* the app's own controls (app.css, dark) */
.bt { font: 600 12px/1 var(--sans); height: 28px; padding: 0 10px; border-radius: 6px; display: inline-flex; align-items: center; justify-content: center; gap: 6px; border: 1px solid var(--line); background: var(--surface); color: var(--text); white-space: nowrap; }
.bt.p { background: var(--blue); border-color: var(--blue); color: var(--surface); }
.bt.q { background: transparent; border-color: transparent; color: var(--muted); }
.bt.dz { color: var(--red); border-color: color-mix(in srgb,var(--red) 55%,var(--line)); background: transparent; }
.bt.i { width: 28px; padding: 0; font-size: 14px; }
.a { color: var(--link); font-weight: 600; text-decoration: none; white-space: nowrap; }
.mu { color: var(--muted); } .fa { color: var(--faint); }
.seg { display: inline-flex; border: 1px solid var(--line); border-radius: 6px; overflow: hidden; height: 28px; }
.seg b { font: 600 12px/26px var(--sans); padding: 0 10px; border-right: 1px solid var(--line); white-space: nowrap; color: var(--text); }
.seg b:last-child { border-right: 0; } .seg b.on { background: var(--sel); color: var(--link); } .seg i { font-style: normal; font-weight: 400; color: var(--muted); } .seg i.r { color: var(--red); font-weight: 700; }
/* the next-step bar, compact (one line) */
.cb { display: flex; align-items: center; gap: 10px; width: 100%; height: 100%; border: 1px solid var(--line); border-radius: 8px; padding: 0 6px 0 12px; background: color-mix(in srgb,var(--raised) 70%,var(--surface)); }
.cb .dot { width: 9px; height: 9px; border-radius: 50%; flex: none; background: var(--faint); }
.cb.amber .dot { background: var(--amber); } .cb.violet .dot { background: var(--violet); } .cb.blue .dot { background: var(--blue); box-shadow: 0 0 0 3px color-mix(in srgb,var(--blue) 25%,transparent); }
.cb .t { flex: 1; min-width: 0; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; } .cb .t b { font-weight: 700; } .cb .t span { color: var(--muted); }
.cb.tl .t { white-space: normal; line-height: 1.35; } .cb.tl .t span { display: block; font-size: 12.5px; }
.menu { background: var(--raised); border: 1px solid var(--line); border-radius: 8px; box-shadow: 0 10px 28px rgba(0,0,0,.5); padding: 4px; font-size: 13px; width: 100%; }
.menu div { padding: 6px 10px; border-radius: 5px; display: flex; justify-content: space-between; gap: 12px; } .menu small { color: var(--faint); }
.menu hr { border: 0; border-top: 1px solid var(--line); margin: 3px 0; } .menu .red { color: var(--red); }
/* change table */
.chg { margin: 14px 0 0; display: grid; grid-template-columns: 30px minmax(0,1fr) minmax(0,1fr); gap: 7px 16px; font-size: 14px; max-width: 1300px; }
.chg .h { font: 700 11px/1 var(--sans); letter-spacing: .08em; text-transform: uppercase; color: var(--faint); padding-bottom: 4px; }
.chg .was { color: var(--muted); }
.keep { margin: 12px 0 0; color: var(--faint); font-size: 13px; } .keep b { color: var(--green); }
.new { font: 700 10px/1 var(--sans); letter-spacing: .06em; color: var(--violet); border: 1px solid var(--violet); border-radius: 4px; padding: 2px 5px; margin-left: 4px; vertical-align: 2px; }
.code { font: 12px var(--mono); background: var(--raised); padding: 2px 6px; border-radius: 4px; }
ol.rules { padding-left: 20px; color: var(--muted); max-width: 1100px; } ol.rules li { margin: 0 0 6px; } ol.rules b { color: var(--text); }
""".replace('FONT', FONT)

JS = """<script>
function fit(){ for (const s of document.querySelectorAll('.shot')) { const k = s.clientWidth / 1400; const sc = s.firstElementChild; sc.style.transform = 'scale(' + k + ')'; s.style.height = (900 * k) + 'px'; } }
addEventListener('resize', fit); fit();
</script>"""

_img = {}
def color_at(name, x, y):
    if name not in _img:
        _img[name] = Image.open(os.path.join(D, name)).convert('RGB')
    r, g, b = _img[name].getpixel((int(x), int(y)))
    return '#%02x%02x%02x' % (r, g, b)

def shot(img, patches=(), marks=(), extra_h=900):
    out = ['<div class="shot"><div class="sc">', f'<img src="{img}" alt="">']
    for p in patches:
        x, y, w, h = p['box']
        bg = p.get('bg', 'auto')
        if bg == 'auto':
            bg = color_at(img, *(p.get('at') or (x + w + 3, y + h // 2)))
        style = f'left:{x}px;top:{y}px;width:{w}px;height:{h}px;' + (f'background:{bg};' if bg else '') + p.get('style', '')
        cls = 'pt ' + p.get('align', '') + (' hl' if p.get('hl', True) else '')
        out.append(f'<div class="{cls}" style="{style}">{p.get("html", "")}</div>')
    for n, x, y in marks:
        out.append(f'<span class="mk" style="left:{x}px;top:{y}px">{n}</span>')
    out.append('</div></div>')
    return '\n'.join(out)

def changes(rows):
    s = ['<div class="chg"><span></span><span class="h">Today</span><span class="h">After</span>']
    for n, was, now in rows:
        s.append(f'<span class="mi">{n}</span><span class="was">{was}</span><span>{now}</span>')
    return '\n'.join(s) + '</div>'

def page(fname, title, lead, body):
    nav = ['<a class="hub" href="index.html">← All pages</a>'] + [
        f'<a href="{f}"{" class=on" if f == fname else ""}>{lbl}</a>' for f, lbl in PAGES]
    doc = f"""<!DOCTYPE html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>{html.escape(title)}</title><style>{CSS}{EXTRA_CSS}</style></head>
<body><div class="wrap"><nav class="toc">{''.join(nav)}</nav>
<h1>{title}</h1><p class="lead">{lead}</p>
{body}
</div>{JS}</body></html>"""
    with open(os.path.join(D, fname), 'w', encoding='utf-8') as f:
        f.write(doc)

def before_after(img, patches, marks_before, marks_after=None, cap_after='After'):
    return (f'<p class="cap">Today</p>{shot(img, (), marks_before)}'
            f'<p class="cap after">{cap_after}</p>{shot(img, patches, marks_after if marks_after is not None else marks_before)}')

# ---- shared bits -------------------------------------------------------------------------------------------------
def bar(kind, bold, muted, acts, two=False):
    return (f'<div class="cb {kind}{" tl" if two else ""}"><span class="dot"></span>'
            f'<span class="t"><b>{bold}</b>{(" · " if not two else "") + f"<span>{muted}</span>" if muted else ""}</span>{acts}</div>')
P = lambda t: f'<span class="bt p">{t}</span>'
O = lambda t: f'<span class="bt">{t}</span>'
Q = lambda t: f'<span class="bt q">{t}</span>'
I = lambda t, title='': f'<span class="bt q i" title="{title}">{t}</span>'
DZ = lambda t: f'<span class="bt dz">{t}</span>'
L = lambda t: f'<span class="a">{t}</span>'
MORE = I('⋯', 'More actions')

EXTRA_CSS = ''
STATES = {}  # filled by main from the older files
