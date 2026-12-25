# -*- coding: utf-8 -*-
"""生成双语许可协议 RTF 文件（纯 ASCII 转义，适配任意 MSI 代码页）。

用法（在仓库根目录执行）：
    python installer\\tools\\generate-licenses.py

生成文件：
  - installer/assets/License.en-US.rtf
  - installer/assets/License.zh-CN.rtf

说明：
  Windows Installer 的 ScrollableText 控件直接把文本传给 RichEdit。
  把所有非 ASCII 字符写成标准 RTF Unicode 转义（\\uXXXX?），整个 RTF
  文件保持 100% 纯 ASCII，从而完全免疫 MSI Codepage=936 / 1252 的编解码差异。
"""

from __future__ import annotations

from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
ASSETS_DIR = REPO_ROOT / "installer" / "assets"


def rtf_escape(text: str) -> str:
    out: list[str] = []
    for ch in text:
        code = ord(ch)
        if ch == "\\":
            out.append("\\\\")
        elif ch == "{":
            out.append("\\{")
        elif ch == "}":
            out.append("\\}")
        elif ch == "\n":
            out.append("\\line ")
        elif 32 <= code <= 126:
            out.append(ch)
        else:
            # RTF uses signed 16-bit integer for \uN
            signed = code if code < 32768 else code - 65536
            out.append(f"\\u{signed}?")
    return "".join(out)


def build_rtf(font_name: str, title: str, subtitle: str, sections: list[tuple[str, str]], footer: str) -> str:
    # Color table: cf1 = Deep Navy (#1E3A5F), cf2 = Slate Dark (#0F172A), cf3 = Muted (#526277)
    lines = [
        r"{\rtf1\ansi\ansicpg936\deff0\nouicompat",
        r"{\fonttbl{\f0\fnil\fcharset134 " + rtf_escape(font_name) + r";}}",
        r"{\colortbl ;\red30\green58\blue95;\red15\green23\blue42;\red82\green98\blue119;}",
        r"\viewkind4\uc1",
        r"\pard\sa80\sl276\slmult1\cf1\b\f0\fs24 " + rtf_escape(title) + r"\b0\par",
        r"\pard\sa160\sl260\slmult1\cf3\fs18 " + rtf_escape(subtitle) + r"\par",
    ]

    for heading, body in sections:
        lines.append(
            r"\pard\sb60\sa40\sl260\slmult1\cf1\b\fs20 " + rtf_escape(heading) + r"\b0\par"
        )
        lines.append(
            r"\pard\li160\sa110\sl276\slmult1\cf2\fs19 " + rtf_escape(body) + r"\par"
        )

    lines.append(
        r"\pard\sb120\sa60\sl260\slmult1\cf3\b\fs18 " + rtf_escape(footer) + r"\b0\par"
    )
    lines.append("}")
    return "\n".join(lines) + "\n"


SECTIONS_ZH = [
    (
        "一、授权使用",
        "本软件（ScreenLink）免费授权供您在自有组织内部用于合法的桌面投屏、"
        "第二显示器扩展与触控回传。未经明确书面许可，不得用于商业转售。",
    ),
    (
        "二、授权范围",
        "您仅可对本机及已获得所有者明确授权的电脑使用本软件。"
        "严禁将本工具用于任何未经授权的设备控制或数据获取行为。"
        "网络模式下的连接必须通过软件自带的配对码认证。",
    ),
    (
        "三、免责声明",
        "本软件按「现状（AS IS）」提供，不附带任何明示或默示的担保，"
        "包括但不限于适销性、特定用途适用性及不侵权担保。"
        "投屏画面可能被目标系统的安全策略（UIPI / 安全桌面）限制，"
        "虚拟 HID 驱动属于可选组件，使用前请自行评估。",
    ),
    (
        "四、责任限制",
        "在适用法律允许的最大范围内，因使用或无法使用本软件而导致的任何直接、"
        "间接、附带或后果性损失，均由使用者自行承担。",
    ),
    (
        "五、数据与隐私边界",
        "您的配对码、配置、日志与接收文件均仅保存在本机"
        "（默认位于 %ProgramData%\\ScreenLink 与 %USERPROFILE%\\Downloads\\ScreenLink）。"
        "软件不会向任何外部服务器上传桌面画面、按键或文件内容。",
    ),
    (
        "六、虚拟显示与 HID 驱动",
        "可选的虚拟显示器驱动与虚拟 HID 驱动会改变系统显示与输入设备拓扑，"
        "请确认您有权在本机安装设备驱动；"
        "卸载 ScreenLink 不会自动移除这些驱动，如需移除请在「设备管理器」中操作。",
    ),
    (
        "七、协议终止",
        "若您违反上述任何条款，本授权将自动终止，"
        "您必须立即停止使用本软件并卸载或删除所有副本。",
    ),
]


SECTIONS_EN = [
    (
        "1. Grant of License",
        "ScreenLink is licensed free of charge for lawful desktop casting, "
        "secondary-display extension and touch feedback within your own organization.",
    ),
    (
        "2. Authorized Scope",
        "You may use this software only on computers you own or have explicit "
        "written authorization to administer. Use against unauthorized devices or "
        "for unauthorized data access is strictly prohibited. Network connections "
        "must pass the software's built-in pairing-code authentication.",
    ),
    (
        "3. No Warranty",
        "This software is provided \"as is\", without warranty of any kind, express "
        "or implied, including but not limited to warranties of merchantability, "
        "fitness for a particular purpose, and non-infringement. Casting may be "
        "restricted by target security policies (UIPI / secure desktop); the "
        "virtual HID driver is optional and should be evaluated before use.",
    ),
    (
        "4. Limitation of Liability",
        "To the maximum extent permitted by applicable law, you assume full "
        "responsibility for any direct, indirect, incidental, or consequential "
        "damages arising from your use of this software.",
    ),
    (
        "5. Local Data & Privacy",
        "Your pairing codes, settings, logs and received files remain strictly on "
        "this machine (by default under %ProgramData%\\ScreenLink and "
        "%USERPROFILE%\\Downloads\\ScreenLink). The software never uploads "
        "desktop frames, keystrokes or file contents to any external server.",
    ),
    (
        "6. Virtual Display & HID Drivers",
        "The optional virtual display and virtual HID drivers change the system's "
        "display and input device topology. Make sure you are allowed to install "
        "device drivers on this machine. Uninstalling ScreenLink does not remove "
        "those drivers - remove them from Device Manager if you no longer need them.",
    ),
    (
        "7. Termination",
        "This license terminates automatically if you breach any of these terms. "
        "Upon termination, you must immediately stop using the software and remove "
        "all installed copies.",
    ),
]


def main() -> int:
    ASSETS_DIR.mkdir(parents=True, exist_ok=True)

    zh_rtf = build_rtf(
        "Microsoft YaHei UI",
        "ScreenLink 软件许可协议",
        "把 Windows 桌面投到安卓平板 — 请仔细阅读以下条款",
        SECTIONS_ZH,
        "勾选下方「我已阅读并接受许可协议条款」后，即可继续安装。",
    )
    en_rtf = build_rtf(
        "Segoe UI",
        "ScreenLink License Agreement",
        "Cast your Windows desktop to an Android tablet",
        SECTIONS_EN,
        "Select \"I accept the terms in the License Agreement\" below to continue.",
    )

    (ASSETS_DIR / "License.zh-CN.rtf").write_text(zh_rtf, encoding="ascii")
    (ASSETS_DIR / "License.en-US.rtf").write_text(en_rtf, encoding="ascii")
    print("generated License.zh-CN.rtf and License.en-US.rtf")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
