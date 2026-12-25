"""按语言生成安装包用的 .wxs。

为什么不用 WiX 的 .wxl 机制
--------------------------
WiX 的 `[!StringId]` 写法（.wxl 里的字符串 + 控件里写 `[!Id]`）在 WiX v6 上
**解析不出内容**：控件文字会变成空串，窗口标题也跟着变空——
安装向导直接没有标题，比全是英文还糟。

所以改成在构建前把 .wxl 里的文案直接替换进 .wxs：

  1. .wxs 里写 Text="[!WelcomeTitle]" 这样的占位符（单一来源，翻译只看 .wxl）
  2. 本脚本读 .wxl，把占位符换成对应语言的文字，生成一份临时的 .wxs
  3. wix build 用那份临时 .wxs 编译

好处：文案只有一份（.wxl），生成过程确定可复现，
不会出现「某台机器上安装向导没标题」这种玄学问题。

用法：python apply_strings.py <模板.wxs> <Strings.xl> <输出.wxs>
"""

from __future__ import annotations

import io
import re
import sys
import xml.etree.ElementTree as ET

WXL_NS = "{http://wixtoolset.org/schemas/v4/wxl}"


def load_strings(path: str) -> dict[str, str]:
    root = ET.parse(path).getroot()
    result: dict[str, str] = {}

    for node in root.iter():
        if not node.tag.endswith("String"):
            continue

        key = node.get("Id")
        if not key:
            continue

        # WiX v6 用 Value 属性；老版本用元素内容，两者都认。
        value = node.get("Value")
        if value is None:
            value = node.text or ""

        result[key] = value

    return result


def escape(value: str) -> str:
    return (
        value.replace("&", "&amp;")
        .replace("<", "&lt;")
        .replace(">", "&gt;")
        .replace('"', "&quot;")
        .replace("\r\n", "&#x0D;&#x0A;")
        .replace("\n", "&#x0D;&#x0A;")
    )


def main() -> int:
    if len(sys.argv) != 4:
        print(__doc__)
        return 2

    template, wxl, output = sys.argv[1], sys.argv[2], sys.argv[3]
    strings = load_strings(wxl)
    if not strings:
        print(f"语言文件里没有找到任何字符串：{wxl}")
        return 1

    text = io.open(template, encoding="utf-8").read()
    missing: list[str] = []

    def replace(match: "re.Match[str]") -> str:
        attribute, style, key, tail = match.group(1), match.group(2), match.group(3), match.group(4)
        if key not in strings:
            missing.append(key)
            return match.group(0)

        # 尾巴（tail）原样保留：那里可能放着运行时要格式化的属性引用，
        # 例如 Text="[DlgBody][!ReadyPathLabel] [INSTALLFOLDER]"。
        return f'{attribute}="{style}{escape(strings[key])}{tail}"'

    # Text="[!Id]" / Title="[!Id]" / Description="[!Id]" / FaceName="[!Id]"
    # / DisplayName="[!Id]"（服务的显示名）/ Message="[!Id]" / Value="[!Id]"
    #
    # 文字前面可以带一个**文字样式前缀**，那是 MSI 自带的 TextStyle
    # 机制：Windows Installer 看到 {&DlgBody} 就用 TextStyle 表里定义的
    # 字体/字号渲染这段文字，并把前缀去掉。
    #
    # **前缀必须带 &**（.wxs 里写成 {&amp;DlgBody}）：
    # 写成 [DlgBody] 会被当成属性引用（属性不存在就替换成空串，样式等于
    # 没写），写成 {DlgBody} 则原样显示花括号——这两种都实测过。
    #
    # 占位符后面还可以跟一小段尾巴（尾巴里的 [PROPERTY] 由
    # Windows Installer 在运行时解析），例如：
    #   Text="{&amp;DlgBody}[!ReadyPathLabel] [INSTALLFOLDER]"
    #
    # FaceName 也走同一套替换：字体名按语言不同（中文包用雅黑，
    # 英文包用 Segoe UI），所以放在语言包里。
    text = re.sub(
        r'\b(Text|Title|Description|FaceName|Message|Value|DisplayName|DowngradeErrorMessage)="((?:\{&amp;[A-Za-z0-9_]+\})?)\[!(\w+)\]([^"]*)"',
        replace,
        text,
    )

    if missing:
        print("语言文件缺少这些字符串：" + ", ".join(sorted(set(missing))))
        return 1

    # 检查有没有漏掉的占位符。
    # 注释里也会出现 [!StringId] 这样的说明文字，先把注释去掉再查。
    without_comments = re.sub(r"<!--.*?-->", "", text, flags=re.DOTALL)
    leftover = re.findall(r"\[!(\w+)\]", without_comments)
    if leftover:
        print("还有没替换掉的占位符：" + ", ".join(sorted(set(leftover))))
        return 1

    io.open(output, "w", encoding="utf-8", newline="").write(text)
    print(f"已生成 {output}（{len(strings)} 条文案）")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
