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


ARCHIVE = Question(type="short", stem="简述Studio Pro中管理片段的基本流程。")
EXPORT = Question(type="short", stem="简述Studio导出高清MP4文件的编码参数。")


@pytest.mark.parametrize(
    "prompt",
    [
        ARCHIVE,
        ARCHIVE.model_copy(update={"stem": "1. " + ARCHIVE.stem}),
        StemQuery(stem="１． 简述 Studio Pro 中管理片段的基本流程。"),
        StemQuery(stem="管理片段的基本流程"),
        PartialQuery(type="partial", stem="Studio Pro中管理片段"),
    ],
)
def test_short_references_are_scoped_stable_and_read_only(prompt):
    rows = [
        row(70, ARCHIVE, "另一份参考文本", 2),
        row(42, ARCHIVE, "较早的参考文本", 7),
        row(71, EXPORT, "导出参数", 7),
    ]
    for order in (rows, reversed(rows)):
        index = QuestionIndex(order)
        for preferred, expected in ((0, 42), (2, 70), (7, 42), (3, 42)):
            hit = index.find(0, prompt, preferred_bank=preferred, verify_edits=True)
            assert hit.row_id == expected and hit.question == ARCHIVE
        assert index.find(7, prompt, preferred_bank=2).row_id == 42
        assert index.find(2, prompt).row_id == 70
        assert index.find(3, prompt) is None
        assert len(index.entries) == 3


@pytest.mark.parametrize(
    "prefix",
    [
        "尾部渲染。 4. ",
        "尾部渲染。4.",
        "尾部渲染。\n４．",
        "尾部渲染。第4题：",
        "尾部渲染。4、",
        "尾部渲染。（4）",
        "尾部渲染。 4.【简答题】",
        "尾部渲染。4",
        "尾部渲染4.",
        "④ ",
        "4 。 ",
        "4 ",
    ],
)
def test_cropped_previous_answer_before_numbered_prompt(prefix):
    index = QuestionIndex([row(8, EXPORT, "参数"), row(9, ARCHIVE, "流程", 2)])
    text = prefix + "简述 Studio 导出高清 MP4 文件的编码参数。"
    for query in (
        StemQuery(stem=text),
        Question(type="short", stem=text),
        PartialQuery(type="partial", stem=text),
    ):
        assert index.find(0, query, verify_edits=True).row_id == 8


@pytest.mark.parametrize(
    "text",
    [
        "帧率25。4. " + EXPORT.stem,
        "不要转码。4. " + EXPORT.stem,
        "简述片段归档流程。4. " + EXPORT.stem,
        "3. 简述片段归档流程。4. " + EXPORT.stem,
        "片段。4.2" + EXPORT.stem,
        "压缩格式H.264" + EXPORT.stem,
        "MP4" + EXPORT.stem,
        "片段。4. " + EXPORT.stem.replace("MP4", "MP3"),
        "片段。4. " + EXPORT.stem.replace("导出", "导入"),
    ],
)
def test_numbered_cleanup_preserves_context_values_and_other_questions(text):
    index = QuestionIndex([row(8, EXPORT, "参数")])
    assert index.find(0, StemQuery(stem=text), verify_edits=True) is None


def test_full_stem_precedes_a_similar_longer_question_but_shared_crop_is_a_tie():
    extended = EXPORT.model_copy(update={"stem": EXPORT.stem + "同时给出音频设置。"})
    index = QuestionIndex(
        [
            row(1, extended, "另一题"),
            row(2, EXPORT, "一种写法", 2),
            row(3, EXPORT, "另一种写法", 3),
        ]
    )
    assert index.find(0, StemQuery(stem="4. " + EXPORT.stem)).row_id == 2
    assert index.find(0, StemQuery(stem=extended.stem)).row_id == 1
    with pytest.raises(AmbiguousStem):
        index.find(0, StemQuery(stem="导出高清MP4文件"), preferred_bank=2)


def test_consensus_without_options_does_not_hide_real_conflicts():
    q = Question(
        type="single", stem="视频发布时常用的格式是？", options=["MP4（H.264）", "AVI"]
    )
    alt = q.model_copy(update={"options": ["MOV", "MP4 (H.264)"]})
    third = q.model_copy(update={"options": ["MOV", "MP4 (H.265)"]})
    first = [row(8, q, q.options[0]), row(9, alt, alt.options[1], 2)]
    clue = StemQuery(stem=q.stem)
    hit = QuestionIndex(first).find(0, clue)
    assert hit.text_only and hit.options_from_bank
    assert hit.result["answers"] == [q.options[0]]
    conflict = QuestionIndex(first + [row(10, third, third.options[1], 3)])
    with pytest.raises(AmbiguousStem):
        conflict.find(0, clue, preferred_bank=1)
    assert conflict.find(0, third).row_id == 10
    assert (
        conflict.find(
            0, PartialQuery(type="partial", stem=q.stem, options=["AVI"])
        ).row_id
        == 8
    )


def test_conflicting_objective_answers_still_require_disambiguation():
    blank = Question(type="blank", stem="标准采样数为____个。")
    for question, a, b in [(PANEL, "用户界面", "常规"), (blank, "12", "24")]:
        index = QuestionIndex([row(1, question, a), row(2, question, b, 2)])
        for query in [question, StemQuery(stem=question.stem)]:
            with pytest.raises(AmbiguousStem):
                index.find(0, query, preferred_bank=1)


def test_literal_short_instruction_keeps_distinctive_crop_ahead_of_software_name():
    unrelated = PANEL.model_copy(
        update={"stem": "Studio导出媒体时，可以选择的内容有哪些？"}
    )
    index = QuestionIndex(
        [row(1, unrelated, "常规"), row(2, EXPORT, "例一"), row(3, ARCHIVE, "例二", 2)]
    )
    assert (
        index.find(0, StemQuery(stem="简述 Studio 导出"), verify_edits=True).row_id == 2
    )
    with pytest.raises(AmbiguousStem):
        index.find(0, StemQuery(stem="简述Studio"), verify_edits=True)


def test_exact_fingerprint_may_not_resolve_opposing_answers_by_a_serial_or_space():
    first = Question(
        type="single", stem="在 Studio 中默认选择哪个轨道？", options=["首轨", "末轨"]
    )
    second = first.model_copy(update={"stem": "3.在Studio中默认选择哪个轨道？"})
    complete = second.model_copy(
        update={"options": ["首轨", "末轨", "当前轨", "所有轨道"]}
    )
    index = QuestionIndex(
        [
            row(1, first, "首轨", 1),
            row(2, second, "末轨", 2),
            row(3, complete, "当前轨", 1),
        ]
    )
    for query in (first, second, first.model_copy(update={"stem": "5. " + first.stem})):
        with pytest.raises(AmbiguousStem, match="同题答案冲突"):
            index.find(0, query, preferred_bank=1)
    assert index.find(0, complete).row_id == 3
    assert index.find(1, first).row_id == 1
    assert index.find(2, second).row_id == 2


def test_short_reference_versions_do_not_exhaust_the_fuzzy_shortlist():
    rows = [row(i, ARCHIVE, f"版本{i}", i) for i in range(1, 70)]
    index = QuestionIndex([*rows, row(70, EXPORT, "另一题", 1)])
    clue = StemQuery(stem="管理片段的基本流程")
    assert index.find(0, clue, preferred_bank=69).row_id == 69
    with pytest.raises(AmbiguousStem):
        index.find(0, StemQuery(stem="简述Studio"))
