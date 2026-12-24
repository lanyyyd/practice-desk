"""Render synthetic practice pages in Chromium. No user screenshots or network."""

import io
import json
import os
import sys
from html import escape
from pathlib import Path
from PIL import Image
from playwright.sync_api import sync_playwright

out = Path(sys.argv[1])
out.mkdir(parents=True, exist_ok=True)
questions = [
    ("single", "中国的首都是哪里？", ["上海", "广州", "北京", "深圳"]),
    ("multi", "以下哪些是直辖市？", ["上海", "北京", "广州", "成都"]),
    ("judge", "地球绕太阳公转。", ["正确", "错误"]),
    ("blank", "一年有____个月。", []),
    ("short", "请简述光合作用。", []),
    ("single", "下列哪一项不属于可再生能源？", ["太阳能", "风能", "煤炭", "水能"]),
    (
        "multi",
        "下列哪些行为有助于节约用水？",
        ["及时关闭水龙头", "定期检查水管", "长时间打开水龙头", "收集雨水浇花"],
    ),
    ("judge", "在标准大气压下，水的沸点为100摄氏度。", ["正确", "错误"]),
    ("blank", "中国的首都是（ ）。", []),
    ("short", "请结合生活中的例子，说明垃圾分类对保护环境的意义。", []),
    ("single", "以下哪种动物不是哺乳动物？", ["鲸鱼", "海豚", "企鹅", "蝙蝠"]),
    ("multi", "以下哪些城市位于长江沿岸？", ["重庆", "武汉", "南京", "西安"]),
    ("judge", "冬季北半球的昼长一定大于夜长。", ["正确", "错误"]),
    ("blank", "一个小时有____分钟，一分钟有____秒。", []),
    ("short", "结合实际工作，简述如何提高团队协作效率。", []),
    (
        "single",
        "在以下四个年份中，哪一年是闰年？",
        ["1900年", "2000年", "2100年", "2200年"],
    ),
    (
        "multi",
        "在下列行为中，哪些属于合理利用自然资源的做法？",
        ["随手关灯", "循环使用纸张", "浪费粮食", "使用节水设备"],
    ),
    ("judge", "1千米等于1000米。", ["正确", "错误"]),
    ("blank", "我国的国旗是____。", []),
    ("short", "请举出两个具体例子，比较公共交通和自驾出行对城市环境的不同影响。", []),
]
holdout = [
    ("single", "以下哪一种物质在常温下是液体？", ["铜", "酒精", "氧气", "干冰"]),
    (
        "multi",
        "下列选项中，哪些属于中国传统节日？",
        ["春节", "端午节", "中秋节", "元旦"],
    ),
    ("judge", "所有金属在常温下都是固体。", ["正确", "错误"]),
    ("blank", "一周有____天。", []),
    ("short", "请说明制定个人学习计划的三个好处。", []),
    (
        "single",
        "下列哪个数字最接近地球绕太阳公转一周的天数？",
        ["24", "180", "365", "720"],
    ),
    ("multi", "下列哪些物品可以回收利用？", ["废纸箱", "玻璃瓶", "旧报纸", "剩饭"]),
    ("judge", "声音在真空中也能传播。", ["正确", "错误"]),
    ("blank", "长江最终流入____海。", []),
    ("short", "为什么夏季使用空调时要定期清洗过滤网？", []),
]
if "--holdout" in sys.argv:
    questions = holdout
names = dict(
    single="单选题", multi="多选题", judge="判断题", blank="填空题", short="简答题"
)
samples = []
with sync_playwright() as p:
    browser = p.chromium.launch(executable_path=os.getenv("CHROMIUM"))
    for size, color, mode in [
        (18, "#162f40", "plain"),
        (20, "#162f40", "radio"),
        (15, "#666", "compact"),
    ]:
        page = browser.new_page()
        for kind, stem, options in questions:
            marker = (
                ""
                if mode != "radio"
                else (
                    '<input type="checkbox">'
                    if kind == "multi"
                    else '<input type="radio">'
                )
            )
            opts = "".join(
                f"<div>{marker}{chr(65 + i)}. {escape(x)}</div>"
                for i, x in enumerate(options)
            )
            page.set_content(f"""<style>
            body {{font: {size}px/{1.4 if mode == "compact" else 1.9} 'Noto Sans CJK SC',sans-serif; color:{color};}}
            article {{width:{340 if mode == "compact" else 610}px;padding:12px}}
            header {{color:#08766f}}input {{margin-right:10px}}
            </style><article><header>{names[kind]}</header><div>{escape(stem)}</div>{opts}</article>""")
            png = page.locator("article").screenshot()
            im = Image.open(io.BytesIO(png)).convert("RGB")
            file = f"{mode}-{len(samples)}"
            (out / (file + ".raw")).write_bytes(im.tobytes("raw", "BGRX"))
            samples.append(
                dict(
                    file=file,
                    w=im.width,
                    h=im.height,
                    type=kind,
                    stem=stem,
                    options=options,
                )
            )
        page.close()
    browser.close()
(out / "cases.json").write_text(
    json.dumps(samples, ensure_ascii=False), encoding="utf-8"
)
