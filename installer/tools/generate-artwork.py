# -*- coding: utf-8 -*-
"""生成 ScreenLink MSI 安装向导使用的品牌位图资源（24-bit BMP）。

用法（在仓库根目录执行）：
    python installer\\tools\\generate-artwork.py

生成文件（installer/assets/）：
  - wizard-hero.bmp           欢迎 / 完成 / 退出页整幅背景（左深蓝品牌栏 + 右洁白画布）
  - wizard-banner.bmp         内页顶部品牌横幅（深海蓝渐变 + Logo 徽章）
  - wizard-card-hero.bmp      欢迎 / 完成页右侧内容卡片底图（白底配浅蓝灰卡片）
  - wizard-card-interior.bmp  内页（确认配置 / 安装进度）信息卡片底图（系统灰底配纯白卡片）

所有颜色严格对齐 InnerConnect/Themes/Tokens.xaml：
  ColorLogoBackdrop = #0F2740
  ColorHeaderBar    = #1E3A5F
  ColorPrimaryLight = #2B4E7A
  ColorBorder       = #E2E8F0
  ColorSubtle       = #F8FAFD
"""

from __future__ import annotations

import math
from pathlib import Path
from PIL import Image, ImageDraw, ImageFilter

REPO_ROOT = Path(__file__).resolve().parents[2]
LOGO_PATH = REPO_ROOT / "windows" / "ScreenLink.Windows.Core" / "Assets" / "screenlink.png"
ASSETS_DIR = REPO_ROOT / "installer" / "assets"

# Exact Tokens.xaml palette
NAVY_DEEP = (11, 27, 48)       # #0B1B30
NAVY_DARK = (15, 39, 64)       # #0F2740 (ColorLogoBackdrop)
NAVY_PRIMARY = (30, 58, 95)    # #1E3A5F (ColorHeaderBar)
NAVY_LIGHT = (43, 78, 122)     # #2B4E7A (ColorPrimaryLight)
CYAN_GLOW = (56, 189, 248)     # #38BDF8 (subtle radar accent)
WHITE = (255, 255, 255)
SYS_GRAY = (240, 240, 240)     # Windows standard COLOR_BTNFACE (#F0F0F0)
CARD_SUBTLE = (244, 248, 252)  # #F4F8FC
BORDER_SOFT = (214, 224, 236)  # #D6E0EC


def lerp(a: int, b: int, t: float) -> int:
    return int(round(a + (b - a) * t))


def lerp_rgb(c1: tuple[int, int, int], c2: tuple[int, int, int], t: float) -> tuple[int, int, int]:
    return (lerp(c1[0], c2[0], t), lerp(c1[1], c2[1], t), lerp(c1[2], c2[2], t))


def make_vertical_gradient(w: int, h: int, top: tuple[int, int, int], mid: tuple[int, int, int], bottom: tuple[int, int, int]) -> Image.Image:
    img = Image.new("RGBA", (w, h))
    draw = ImageDraw.Draw(img)
    for y in range(h):
        t = y / max(1, h - 1)
        if t < 0.5:
            c = lerp_rgb(top, mid, t * 2.0)
        else:
            c = lerp_rgb(mid, bottom, (t - 0.5) * 2.0)
        draw.line([(0, y), (w, y)], fill=c + (255,))
    return img


def make_horizontal_gradient(w: int, h: int, left: tuple[int, int, int], mid: tuple[int, int, int], right: tuple[int, int, int]) -> Image.Image:
    img = Image.new("RGBA", (w, h))
    draw = ImageDraw.Draw(img)
    for x in range(w):
        t = x / max(1, w - 1)
        if t < 0.55:
            c = lerp_rgb(left, mid, t / 0.55)
        else:
            c = lerp_rgb(mid, right, (t - 0.55) / 0.45)
        draw.line([(x, 0), (x, h)], fill=c + (255,))
    return img


def load_circular_logo(size: int) -> Image.Image:
    """加载 app-logo.png 并用羽化圆形遮罩融入深蓝背景，去掉方形硬边。"""
    src = Image.open(LOGO_PATH).convert("RGBA")
    src = src.resize((size, size), Image.Resampling.LANCZOS)

    # Create radial alpha mask so outer dark square fades smoothly into the navy backdrop
    mask = Image.new("L", (size, size), 0)
    cx = size / 2.0
    cy = size / 2.0
    r_inner = size * 0.42
    r_outer = size * 0.495
    px = mask.load()
    for y in range(size):
        dy = y - cy
        for x in range(size):
            dx = x - cx
            dist = math.hypot(dx, dy)
            if dist <= r_inner:
                px[x, y] = 255
            elif dist >= r_outer:
                px[x, y] = 0
            else:
                t = (r_outer - dist) / (r_outer - r_inner)
                # Smoothstep
                t = t * t * (3 - 2 * t)
                px[x, y] = int(255 * t)

    out = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    out.paste(src, (0, 0), mask)
    return out


def add_radial_glow(canvas: Image.Image, cx: int, cy: int, radius: int, color: tuple[int, int, int], peak_alpha: int) -> None:
    glow = Image.new("RGBA", canvas.size, (0, 0, 0, 0))
    draw = ImageDraw.Draw(glow)
    steps = 32
    for i in range(steps, 0, -1):
        frac = i / steps
        r = int(radius * frac)
        alpha = int(peak_alpha * ((1.0 - frac) ** 2.2))
        if alpha > 0 and r > 0:
            draw.ellipse([cx - r, cy - r, cx + r, cy + r], fill=color + (alpha,))
    canvas.alpha_composite(glow)


def draw_radar_pattern(canvas: Image.Image, cx: int, cy: int, max_r: int, line_alpha: int = 24) -> None:
    overlay = Image.new("RGBA", canvas.size, (0, 0, 0, 0))
    draw = ImageDraw.Draw(overlay)

    # Concentric radar rings
    for r in range(60, max_r + 1, 55):
        draw.ellipse(
            [cx - r, cy - r, cx + r, cy + r],
            outline=CYAN_GLOW + (line_alpha,),
            width=1,
        )

    # Subtle radial crosshairs & diagonal vectors
    for deg in (0, 45, 90, 135, 180, 225, 270, 315):
        rad = math.radians(deg)
        x1 = cx + int(math.cos(rad) * 48)
        y1 = cy + int(math.sin(rad) * 48)
        x2 = cx + int(math.cos(rad) * max_r)
        y2 = cy + int(math.sin(rad) * max_r)
        draw.line([(x1, y1), (x2, y2)], fill=CYAN_GLOW + (max(10, line_alpha // 2),), width=1)

    # Subtle glowing network nodes on intersections
    nodes = [
        (cx - 110, cy - 120, 4),
        (cx + 95, cy - 95, 3),
        (cx - 125, cy + 105, 3),
        (cx + 115, cy + 135, 4),
        (cx - 40, cy + 175, 3),
        (cx + 60, cy - 170, 3),
    ]
    for nx, ny, nr in nodes:
        draw.ellipse([nx - nr, ny - nr, nx + nr, ny + nr], fill=CYAN_GLOW + (line_alpha * 3,))

    canvas.alpha_composite(overlay)


def build_hero_bitmap() -> None:
    """540 x 340 MSI units -> 1080 x 680 px (2x crisp)."""
    w, h = 1080, 680
    sidebar_w = 370  # 185 MSI units

    canvas = Image.new("RGBA", (w, h), WHITE + (255,))

    # Left deep navy sidebar
    sidebar = make_vertical_gradient(sidebar_w, h, NAVY_DEEP, NAVY_DARK, NAVY_PRIMARY)
    cx, cy = sidebar_w // 2, 265
    draw_radar_pattern(sidebar, cx, cy, 290, line_alpha=24)
    add_radial_glow(sidebar, cx, cy, 180, CYAN_GLOW, peak_alpha=42)

    # Paste centered logo emblem
    logo = load_circular_logo(224)
    sidebar.alpha_composite(logo, (cx - logo.width // 2, cy - logo.height // 2))

    # Decorative geometric accent bars & translucent badges (alpha-composited!)
    badge_overlay = Image.new("RGBA", sidebar.size, (0, 0, 0, 0))
    bdraw = ImageDraw.Draw(badge_overlay)
    bar_y = 426
    bdraw.rounded_rectangle([cx - 44, bar_y, cx + 44, bar_y + 4], radius=2, fill=CYAN_GLOW + (185,))
    bdraw.rounded_rectangle([cx - 22, bar_y + 14, cx + 22, bar_y + 17], radius=2, fill=(169, 193, 222, 115))

    # Subtle bottom network status motif badges (3 pillars: Discover / Connect / Audit)
    pill_y = 532
    for idx, dx in enumerate((-80, 0, 80)):
        px = cx + dx
        bdraw.rounded_rectangle(
            [px - 28, pill_y, px + 28, pill_y + 44],
            radius=9,
            fill=(255, 255, 255, 22),
            outline=(169, 193, 222, 68),
            width=1,
        )
        if idx == 0:
            # Radar ring (Discover)
            bdraw.ellipse([px - 10, pill_y + 12, px + 10, pill_y + 32], outline=CYAN_GLOW + (220,), width=2)
            bdraw.ellipse([px - 3, pill_y + 19, px + 3, pill_y + 25], fill=CYAN_GLOW + (240,))
        elif idx == 1:
            # Terminal/Monitor rectangle (Connect)
            bdraw.rounded_rectangle([px - 11, pill_y + 13, px + 11, pill_y + 29], radius=2, outline=(186, 220, 255, 225), width=2)
            bdraw.line([(px - 5, pill_y + 33), (px + 5, pill_y + 33)], fill=(186, 220, 255, 225), width=2)
        else:
            # Shield outline (Audit)
            pts = [(px, pill_y + 11), (px + 10, pill_y + 16), (px + 8, pill_y + 27), (px, pill_y + 33), (px - 8, pill_y + 27), (px - 10, pill_y + 16)]
            bdraw.polygon(pts, outline=(110, 231, 183, 225))

    sidebar.alpha_composite(badge_overlay)

    # Crisp accent line along right edge of sidebar
    sdraw = ImageDraw.Draw(sidebar)
    for y in range(h):
        t = y / max(1, h - 1)
        c = lerp_rgb(CYAN_GLOW, NAVY_LIGHT, t)
        sdraw.line([(sidebar_w - 3, y), (sidebar_w - 1, y)], fill=c + (255,))

    canvas.paste(sidebar, (0, 0))

    # Subtle decorative arc on top-right corner of the white canvas
    right_overlay = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    rdraw = ImageDraw.Draw(right_overlay)
    for r in (130, 195, 260):
        rdraw.ellipse(
            [w - r + 40, -r + 20, w + r + 40, r + 20],
            outline=(30, 58, 95, 12),
            width=2,
        )
    # Bottom hairline separating white hero area from system gray footer
    rdraw.line([(sidebar_w, h - 2), (w, h - 2)], fill=BORDER_SOFT + (255,), width=2)
    canvas.alpha_composite(right_overlay)

    canvas.convert("RGB").save(ASSETS_DIR / "wizard-hero.bmp", format="BMP")


def build_banner_bitmap() -> None:
    """540 x 62 MSI units -> 1080 x 124 px (2x crisp)."""
    w, h = 1080, 124
    banner = make_horizontal_gradient(w, h, NAVY_DARK, NAVY_PRIMARY, NAVY_LIGHT)

    # Subtle geometric rings around the right-aligned logo
    lx, ly = w - 72, h // 2
    draw_radar_pattern(banner, lx, ly, 220, line_alpha=20)
    add_radial_glow(banner, lx, ly, 92, CYAN_GLOW, peak_alpha=46)

    logo = load_circular_logo(88)
    banner.alpha_composite(logo, (lx - logo.width // 2, ly - logo.height // 2))

    # Crisp bottom accent stripe
    bdraw = ImageDraw.Draw(banner)
    for x in range(w):
        t = x / max(1, w - 1)
        c = lerp_rgb(CYAN_GLOW, NAVY_LIGHT, min(1.0, t * 1.15))
        bdraw.line([(x, h - 4), (x, h - 1)], fill=c + (255,))

    banner.convert("RGB").save(ASSETS_DIR / "wizard-banner.bmp", format="BMP")


def build_card_bitmap(filename: str, w: int, h: int, outer_bg: tuple[int, int, int], fill_bg: tuple[int, int, int], accent: tuple[int, int, int]) -> None:
    img = Image.new("RGBA", (w, h), outer_bg + (255,))
    draw = ImageDraw.Draw(img)

    # Crisp card with rounded corners + 1px border + left accent bar
    draw.rounded_rectangle(
        [0, 0, w - 1, h - 1],
        radius=12,
        fill=fill_bg + (255,),
        outline=BORDER_SOFT + (255,),
        width=2,
    )
    # Left brand accent stripe
    draw.rounded_rectangle(
        [0, 0, 10, h - 1],
        radius=6,
        fill=accent + (255,),
    )
    # Square off right edge of accent stripe so it sits cleanly inside card
    draw.rectangle([6, 2, 10, h - 3], fill=accent + (255,))

    img.convert("RGB").save(ASSETS_DIR / filename, format="BMP")


def main() -> int:
    if not LOGO_PATH.is_file():
        raise SystemExit(f"Logo not found: {LOGO_PATH}")

    ASSETS_DIR.mkdir(parents=True, exist_ok=True)
    build_hero_bitmap()
    build_banner_bitmap()
    build_card_bitmap("wizard-card-hero.bmp", 628, 250, WHITE, CARD_SUBTLE, NAVY_LIGHT)
    build_card_bitmap("wizard-card-interior.bmp", 992, 310, SYS_GRAY, WHITE, NAVY_PRIMARY)

    for p in sorted(ASSETS_DIR.glob("*.bmp")):
        im = Image.open(p)
        print(f"generated {p.name}: {im.size[0]}x{im.size[1]} ({p.stat().st_size:,} bytes)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
