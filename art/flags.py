"""Generates the top-bar flags (src/wwwroot/flags/*.svg). Run: python art/flags.py"""
import math, os
OUT = os.path.join(os.path.dirname(__file__), "..", "src", "wwwroot", "flags")

def star(cx, cy, ro, ri=None, rot=-90):
    ri = ri if ri is not None else ro * 0.382
    pts = []
    for k in range(10):
        a = math.radians(rot + k * 36); r = ro if k % 2 == 0 else ri
        pts.append(f"{cx + r * math.cos(a):.2f},{cy + r * math.sin(a):.2f}")
    return "M" + " L".join(pts) + "Z"

def wave_clip(w, h, amp=3.0):
    """Cloth outline: gently wavy top and bottom edges."""
    n = 24
    top = [(w * i / n, amp * math.sin(i / n * 2 * math.pi * 1.5)) for i in range(n + 1)]
    bot = [(w * i / n, h + amp * math.sin(i / n * 2 * math.pi * 1.5)) for i in range(n, -1, -1)]
    return "M" + " L".join(f"{x:.1f},{y:.1f}" for x, y in top + bot) + "Z"

def cloth(w, h, body, pole=True):
    """Wraps flag artwork: wavy outline, folds shading, a pole with a gold finial."""
    pad = 12 if pole else 0
    W, H = w + pad + 2, h + 10
    shade = """<linearGradient id="fold" x1="0" y1="0" x2="1" y2="0">
      <stop offset="0" stop-color="#000" stop-opacity=".22"/><stop offset=".12" stop-color="#fff" stop-opacity=".10"/>
      <stop offset=".28" stop-color="#000" stop-opacity=".16"/><stop offset=".45" stop-color="#fff" stop-opacity=".14"/>
      <stop offset=".62" stop-color="#000" stop-opacity=".14"/><stop offset=".8" stop-color="#fff" stop-opacity=".10"/>
      <stop offset="1" stop-color="#000" stop-opacity=".24"/></linearGradient>
      <linearGradient id="pole" x1="0" y1="0" x2="1" y2="0"><stop offset="0" stop-color="#6b5a3a"/><stop offset=".45" stop-color="#e9dcc0"/><stop offset="1" stop-color="#5a4a2e"/></linearGradient>
      <radialGradient id="finial" cx=".35" cy=".35" r=".7"><stop offset="0" stop-color="#fff6c8"/><stop offset=".5" stop-color="#d4af37"/><stop offset="1" stop-color="#7a5a12"/></radialGradient>"""
    pole_svg = (f'<rect x="1" y="3" width="4" height="{H - 3}" rx="2" fill="url(#pole)"/>'
                f'<circle cx="3" cy="3.5" r="3.4" fill="url(#finial)"/>') if pole else ""
    return (f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {W} {H}">'
            f'<defs>{shade}<clipPath id="c"><path d="{wave_clip(w, h)}"/></clipPath></defs>'
            f'{pole_svg}<g transform="translate({pad},5)"><g clip-path="url(#c)">{body}'
            f'<rect x="0" y="-6" width="{w}" height="{h + 12}" fill="url(#fold)"/></g></g></svg>')

def stripes(w, h, red, white, n=13):
    sh = h / n
    return "".join(f'<rect x="0" y="{i * sh - 4 if i == 0 else i * sh:.2f}" width="{w}" height="{sh + (4 if i in (0, n - 1) else 0) + .3:.2f}" fill="{red if i % 2 == 0 else white}"/>' for i in range(n))

def us(w=190, h=100, red="#B22234", white="#FFFFFF", blue="#3C3B6E", starc="#FFFFFF", extra_defs="", canton_fill=None):
    cw, ch = w * 0.4, h * 7 / 13
    body = stripes(w, h, red, white)
    body += f'<rect x="0" y="-4" width="{cw}" height="{ch + 4}" fill="{canton_fill or blue}"/>'
    sx, sy = cw / 12, ch / 10
    r = h * 0.0616 / 2 * 1.08
    for row in range(9):
        cols = 6 if row % 2 == 0 else 5
        for c in range(cols):
            x = sx * (2 * c + 1 + (row % 2)); y = sy * (row + 1)
            body += f'<path d="{star(x, y, r)}" fill="{starc}"/>'
    return extra_defs + body

def betsy(w=190, h=100):
    cw, ch = w * 0.4, h * 7 / 13
    body = stripes(w, h, "#B22234", "#FFFFFF") + f'<rect x="0" y="-4" width="{cw}" height="{ch + 4}" fill="#3C3B6E"/>'
    R = ch * 0.33
    for i in range(13):
        a = math.radians(-90 + i * 360 / 13)
        body += f'<path d="{star(cw / 2 + R * math.cos(a), ch / 2 + R * math.sin(a), ch * 0.075, rot=-90 + i * 360 / 13)}" fill="#fff"/>'
    return body

def gold(w=190, h=100):
    defs = """<defs><linearGradient id="g1" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#fff1b8"/><stop offset=".5" stop-color="#d4af37"/><stop offset="1" stop-color="#9a7216"/></linearGradient>
      <linearGradient id="g2" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#6b5010"/><stop offset=".5" stop-color="#8a6512"/><stop offset="1" stop-color="#4a370a"/></linearGradient>
      <linearGradient id="gs" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#fff6c8"/><stop offset="1" stop-color="#d4af37"/></linearGradient></defs>"""
    return us(w, h, red="url(#g2)", white="url(#g1)", starc="url(#gs)", canton_fill="#0b0a07", extra_defs=defs)

def gadsden(w=150, h=100):
    """Gadsden flag: yellow field, coiled rattlesnake on grass, motto below."""
    s = ('<defs><radialGradient id="field" cx=".5" cy=".45" r=".75"><stop offset="0" stop-color="#ffd83a"/><stop offset="1" stop-color="#e0b400"/></radialGradient>'
         '<linearGradient id="body" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#8aa83c"/><stop offset=".55" stop-color="#55712a"/><stop offset="1" stop-color="#2f4214"/></linearGradient>'
         '<pattern id="scales" width="3.2" height="2.6" patternUnits="userSpaceOnUse"><path d="M0 1.3 Q1.6 -0.4 3.2 1.3" fill="none" stroke="#1f2d0b" stroke-opacity=".45" stroke-width=".45"/></pattern></defs>')
    s += f'<rect x="0" y="-5" width="{w}" height="{h + 10}" fill="url(#field)"/>'
    # grass
    for i in range(26):
        x = 24 + i * 3.9; hgt = 5 + (i * 7 % 5)
        s += f'<path d="M{x:.1f} 74 q{(-1) ** i * 1.5:.1f} {-hgt / 2:.1f} {(-1) ** i * 0.8:.1f} {-hgt:.1f}" stroke="#4b6b1d" stroke-width="1.3" fill="none" stroke-linecap="round"/>'
    s += '<path d="M20 74 Q75 70 130 74" stroke="#5a7a24" stroke-width="2" fill="none"/>'
    s += '<g transform="translate(75 74) scale(1.12) translate(-75 -74)">'
    # coil: three loops, back to front, each as a thick band with scales and a belly highlight
    loops = [(76, 64, 34, 8.5), (74, 55.5, 28, 7.2), (72, 48, 21, 6)]
    def band(cx, cy, rx, ry, width):
        d = f"M{cx - rx},{cy} A{rx},{ry} 0 1 0 {cx + rx},{cy} A{rx},{ry} 0 1 0 {cx - rx},{cy}"
        return (f'<path d="{d}" fill="none" stroke="#1d2a0c" stroke-width="{width + 2.4}"/>'
                f'<path d="{d}" fill="none" stroke="url(#body)" stroke-width="{width}"/>'
                f'<path d="{d}" fill="none" stroke="url(#scales)" stroke-width="{width}"/>'
                f'<path d="M{cx - rx * .8},{cy + ry * .55} A{rx},{ry} 0 0 0 {cx + rx * .8},{cy + ry * .55}" fill="none" stroke="#d9cf8a" stroke-opacity=".55" stroke-width="1.2"/>')
    for cx, cy, rx, ry in loops:
        s += band(cx, cy, rx, ry, 6.4)
    # neck rising from the top loop, head raised to the right, mouth open
    neck = "M90 46 C 104 40, 98 28, 106 22 C 110 19, 116 19, 118 21"
    s += f'<path d="{neck}" fill="none" stroke="#1d2a0c" stroke-width="8.4" stroke-linecap="round"/>'
    s += f'<path d="{neck}" fill="none" stroke="url(#body)" stroke-width="6" stroke-linecap="round"/>'
    s += f'<path d="{neck}" fill="none" stroke="url(#scales)" stroke-width="6" stroke-linecap="round"/>'
    s += ('<path d="M114 17 C 120 14, 128 16, 130 20 L 124 21 L 130 23 C 127 27, 119 28, 114 25 Z" fill="#5f7d2b" stroke="#1d2a0c" stroke-width="1.2"/>'
          '<path d="M124 21 L130 20 L130 23 Z" fill="#7a1010"/>'
          '<path d="M128 21.5 l6 -2.2 m-6 2.2 l6 1.8" stroke="#c0392b" stroke-width=".9" fill="none" stroke-linecap="round"/>'
          '<circle cx="120.5" cy="18.6" r="1.3" fill="#111"/><circle cx="120.9" cy="18.2" r=".4" fill="#fff"/>'
          '<path d="M117 16.8 q3 -1.6 6 -.4" stroke="#1d2a0c" stroke-width=".8" fill="none"/>')
    # rattle at the tail (left, low)
    for i, (x, y, rx, ry) in enumerate([(41, 66, 3.6, 3), (36.6, 64.6, 3.2, 2.7), (32.8, 63.4, 2.8, 2.4), (29.6, 62.4, 2.3, 2)]):
        s += f'<ellipse cx="{x}" cy="{y}" rx="{rx}" ry="{ry}" fill="#e9dca6" stroke="#6b5a2a" stroke-width=".8" transform="rotate(-20 {x} {y})"/>'
    s += '</g>'
    # motto
    s += (f'<text x="{w / 2}" y="92" text-anchor="middle" font-family="Georgia, \'Times New Roman\', serif" font-weight="700" '
          f'font-size="11" letter-spacing=".6" fill="#1a1a1a" textLength="{w - 22}" lengthAdjust="spacingAndGlyphs">DONT TREAD ON ME</text>')
    return s

os.makedirs(OUT, exist_ok=True)
files = {
    "stars.svg": cloth(190, 100, us()),
    "betsy.svg": cloth(190, 100, betsy()),
    "gold.svg": cloth(190, 100, gold()),
    "a250.svg": cloth(190, 100, us(red="#BF0A30", blue="#002868")),
    "gadsden.svg": cloth(150, 100, gadsden()),
}
for name, svg in files.items():
    open(os.path.join(OUT, name), "w").write(svg)
print("wrote", ", ".join(files))
