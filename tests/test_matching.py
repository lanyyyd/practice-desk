"""Retrieval and disambiguation, independent of the provider and HTTP layer."""

import json

import pytest

from server.matching import AmbiguousStem, QuestionIndex
from server.questions import (
    PartialQuery,
    Question,
    StemQuery,
    capture_query,
    fingerprint,
)


PANEL = Question(
    type="single",
    stem="执行___命令，可以设置浮动控制面板的颜色深浅。",
    options=["单位与标尺", "用户界面", "常规", "性能"],
)


def row(i, q, answer, bank=1):
    return dict(
        id=i,
        bank=bank,
        exact=fingerprint(q),
        question=q.model_dump_json(),
        result=json.dumps(dict(answers=[answer])),
    )


@pytest.fixture(scope="module")
def full_index():
    rows = [
        row(
            i,
            PANEL.model_copy(update={"stem": f"设置浮动控制面板第{i}个按钮的快捷键。"}),
            "常规",
            i % 7 + 1,
        )
        for i in range(1, 1300)
    ]
    # The relevant question was added last, and a lot of options are shared.
    return QuestionIndex([*rows, row(1300, PANEL, "用户界面", 7)])


@pytest.mark.parametrize(
    "text",
    [
        PANEL.stem,
        "设置浮动控制面板的颜色深浅。",
        "12. 设置浮动控制面板的颜色深浅（2分）下一题",
        "【单选题】（本题 1 分）设置浮动控制面板的颜色深浅。",
        "图形设计 Photoshop 2024 操作基础  第 15 题 设置浮动控制面板的颜色深浅。",
        "倒计时 01:22:33 | 第 12 题 / 共 20 题 设置浮动控制面板的颜色深。",
        "工具操作相关试题设置浮动控制面版的颜色深浅",
        "执行什么命令，可以设置浮动控制面板的颜色深浅。",
        "PS基础练习题设置浮动 控制 面板的颜色深",
        "标题栏  12.设置浮动控制面板的颜色深浅 2分",
        "练习题设置浮动控制面板的颜色深浅。确认提交",
        "图形图像处理 21.设置浮动控制面板的颜色深浅。",
        "12.（单项选择题，2分） 设置浮动控制面板的颜色深浅",
        "2026年试卷一模（2分）设置浮动控制面板的颜色深浅。",
        "PS 2024 年期末考试 15. 设置浮动控制面板的颜色深浅",
        "题号12/50（单选）设置浮动控制面板的颜色深浅",
        "【单选题 2分】设置浮动控制面板的颜色深浅",
        "[单选题，1.5分]设置浮动控制面板的颜色深浅。",
        "设置浮动控制面板的颜色深浅。 02:12",
    ],
)
def test_global_noise_and_crops(full_index, text):
    query = StemQuery(**capture_query(dict(stem=text)))
    match = full_index.find(0, query)
    assert match and (match.row_id, match.bank) == (1300, 7)
    assert match.text_only and match.result["answers"] == ["用户界面"]
    assert full_index.find(1, query) is None


def test_non_distinctive_clues_are_not_a_license_to_guess(full_index):
    with pytest.raises(AmbiguousStem) as error:
        full_index.find(0, StemQuery(stem="浮动控制面板"))
    assert not error.value.candidates
    for text in ["正确的是", "下列说法正确的是", "不能设置浮动控制面板的颜色深浅"]:
        assert full_index.find(0, StemQuery(stem=text)) is None


@pytest.mark.parametrize(
    ("stored", "query"),
    [
        ("长度为15厘米的铅笔有几支？", "长度为15毫米的铅笔有几支？"),
        ("角度为15°的锐角有多少个", "角度为150°的锐角有多少个"),
        ("长度为15pt的文字如何显示", "长度为15px的文字如何显示"),
        ("3.14与圆周率的关系是什么", "3.41与圆周率的关系是什么"),
        ("1:2的混合比例是多少", "2:2的混合比例是多少"),
        ("12+3的计算结果是多少", "12-3的计算结果是多少"),
        ("向左移动图层时如何对齐参考线", "向右移动图层时如何对齐参考线"),
        ("下面有关画笔工具的表述正确的是", "下面有关画笔工具的表述不正确的是"),
        ("如何启用图层的透明度调整功能", "如何停用图层的透明度调整功能"),
        ("设置浮动控制面板的颜色深浅", "禁止设置浮动控制面板的颜色深浅"),
        ("不能设置浮动控制面板的颜色深浅", "设置浮动控制面板的颜色深浅"),
        ("调整图层透明度时需要增加色阶", "调整图层透明度时需要减少色阶"),
    ],
)
def test_sensitive_conditions_cannot_be_overridden_by_similar_options(stored, query):
    index = QuestionIndex(
        [row(1, PANEL.model_copy(update={"stem": stored}), "用户界面")]
    )
    assert index.find(0, PANEL.model_copy(update={"stem": query})) is None


def test_read_only_partial_options_and_letter_projection():
    index = QuestionIndex([row(1, PANEL, "用户界面")])
    for values in [["性能"], ["常规", "单位与标"], ["常规", "性能", "用户界面"]]:
        q = PartialQuery(
            type="partial", stem="设置浮动控制面板的颜色深浅。", options=values
        )
        hit = index.find(0, q)
        assert hit.text_only and hit.options_from_bank and hit.question == PANEL
    for values in [["不常规"], ["常规", "从未出现的错误选项"]]:
        q = PartialQuery(type="partial", stem=PANEL.stem, options=values)
        assert index.find(0, q) is None
    reordered = PANEL.model_copy(update={"options": list(reversed(PANEL.options))})
    hit = index.find(0, reordered)
    assert not hit.text_only and hit.question == reordered
    assert hit.result["answers"] == ["用户界面"]


def test_options_can_disambiguate_a_shared_stem_but_not_a_conflict():
    other = PANEL.model_copy(
        update={"options": ["对齐方式", "性能", "图层", "默认设置"]}
    )
    index = QuestionIndex([row(1, PANEL, "用户界面"), row(2, other, "图层", 2)])
    with pytest.raises(AmbiguousStem) as error:
        index.find(0, StemQuery(stem=PANEL.stem))
    assert not error.value.candidates
    partial = PartialQuery(
        type="partial", stem="设置浮动控制面板的颜色深浅。", options=["图层"]
    )
    assert index.find(0, partial).row_id == 2
    only = PartialQuery(type="partial", stem="", options=other.options[:3])
    assert index.find(0, only).text_only
    index = QuestionIndex([row(1, PANEL, "用户界面"), row(2, PANEL, "常规", 2)])
    with pytest.raises(AmbiguousStem) as error:
        index.find(0, PANEL)
    assert not error.value.candidates
    assert index.find(2, PANEL).result["answers"] == ["常规"]


def test_inferred_type_may_recover_multi_and_order_dependent_options_stay_strict():
    multi = PANEL.model_copy(update={"type": "multi"})
    index = QuestionIndex([row(1, multi, "性能")])
    assert index.find(0, PANEL) is None
    assert index.find(0, PANEL.model_copy(update={"inferred": True})).question == multi
    sensitive = PANEL.model_copy(update={"options": [*PANEL.options, "以上都对"]})
    index = QuestionIndex([row(1, sensitive, "以上都对")])
    assert index.find(0, sensitive) is not None
    assert (
        index.find(0, sensitive.model_copy(update={"options": sensitive.options[::-1]}))
        is None
    )
    assert index.find(0, PANEL) is None
