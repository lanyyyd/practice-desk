"""Read-only matching across enabled banks. Import fingerprints stay strict."""

import json
import re
import unicodedata
from collections import defaultdict
from dataclasses import dataclass
from heapq import nlargest
from math import log
from difflib import SequenceMatcher

from .questions import (
    PartialQuery,
    Question,
    StemQuery,
    capture_text,
    fingerprint,
    option_key,
    order_sensitive,
    project,
    typography,
)

_LEAD = re.compile(r"^(?:(?:第\s*\d+\s*题|\d{1,3}\s*[、)]|\d{1,3}[.:](?!\d))\s*)+")
_FILLER = re.compile(
    r"(?<!为)什么|哪一[个种项]|哪个|哪些|哪种|哪项|请问|怎样|如何|怎么|一下|啥"
)
_GENERIC = re.compile(
    r"下列|以下|有关|关于|说法|描述|选项|其中|正确|错误|的是|属于|可以|执行|命令|"
    r"请选择|选择|判断|内容|包括|问题|回答|简述"
)
_NEGATIVE = re.compile(r"不|非(?!常)|错误|禁止|无需|无须|未|除外")
_NEGATED_PREFIX = re.compile(
    r"(?:不|非|未|不能|无法|禁止|不得|不应|不可|不可以|没有|并非|无需|无须|[−-])$"
)
_CRITICAL = re.compile(
    r"\d+(?:[.:]\d+)?(?:%|°[cf]?|[a-z]+|千克|厘米|毫米|千米|公里|公斤|摄氏度|华氏度|"
    r"毫升|分钟|小时|米|克|升|秒|度|元|万元)?|[+*/%=<>≤≥≠×÷^−±-]"
)


def core(stem):
    s = _LEAD.sub("", unicodedata.normalize("NFKC", stem).lower())
    s = re.sub(r"(?<!\d)\.|\.(?!\d)", "", s)
    s = re.sub(r"(?<!\d):|:(?!\d)", "", s)
    s = re.sub(r"[^\w.:+*/%=<>≤≥≠×÷^°−±-]|_", "", s)
    return _FILLER.sub("", s).replace("以下", "下列")


def stem_score(query, stored):
    """Score the part the user supplied, with a bonus for covering the full stem."""
    if not query or not stored:
        return 0
    if query == stored:
        return 1.0
    if len(query) < 4 or len(_GENERIC.sub("", query)) < 2:
        return 0
    coverage = min(1, len(query) / len(stored))
    start = stored.find(query)
    if start >= 0:
        # Omitted context can have its own values. Reject only a cut through a
        # value/unit or a dropped negation directly modifying the visible text.
        end = start + len(query)
        if _NEGATED_PREFIX.search(stored, 0, start) or any(
            m.start() < start < m.end() or m.start() < end < m.end()
            for m in _CRITICAL.finditer(stored)
        ):
            return 0
        return 0.88 + 0.10 * coverage
    # Allow small OCR errors only with a long literal anchor and no changed values.
    if not 9 <= len(query) <= 256 or len(query) > len(stored) + 2:
        return 0
    if _NEGATIVE.findall(query) != _NEGATIVE.findall(stored):
        return 0
    if _CRITICAL.findall(query) != _CRITICAL.findall(stored):
        return 0
    width = len(query) // 3
    if not any(query[i : i + width] in stored for i in (0, width, width * 2)):
        return 0
    anchor = SequenceMatcher(None, query, stored).find_longest_match()
    if anchor.size < max(4, width):
        return 0
    start = max(0, anchor.b - anchor.a)
    segment = stored[start : start + len(query)]
    ratio = SequenceMatcher(None, query, segment, autojunk=False).ratio()
    return 0.80 + 0.08 * coverage + 0.08 * ratio if ratio >= 0.88 else 0


@dataclass
class Match:
    question: Question
    result: dict
    score: float
    options_from_bank: bool = False
    bank: int = 0
    row_id: int = 0
    text_only: bool = False


class AmbiguousStem(ValueError):
    def __init__(self, candidates=()):
        super().__init__(
            "匹配依据不足，请补充题干或选项"
            if len(candidates) == 1
            else "多道题同样匹配，请补充题干或选项"
        )
        self.candidates = candidates


# A title may precede a question number in an OCR line. A number inside
# a unit, formula or decimal must never be mistaken for such a boundary.
_KIND = r"(?:(?:单|多)(?:项)?选(?:择)?|简答|判断|填空|问答)"
_TITLE = re.compile(
    rf"^(?P<title>[^。?？!！,，]{{1,100}}?)(?=第\s*\d{{1,4}}\s*题|"
    rf"[【\[(]{_KIND}题?[】\]):,\s]|\s+\d{{1,3}}[、.](?!\d))"
)
_LABEL = re.compile(
    rf"^(?:[【\[(]\s*{_KIND}题?(?:\s*[,，·:]?\s*(?:本题\s*)?\d+(?:\.\d+)?\s*分)?\s*[】\])]|"
    r"[,·:]?\s*(?:本题\s*)?\d+(?:\.\d+)?\s*分\s*[】\])]|"
    rf"{_KIND}题|题号\s*:?\s*\d{{1,4}}\s*/\s*\d{{1,4}}|"
    r"第\s*\d{1,4}\s*题|(?:\[|\()\d{1,3}(?:\]|\))|"
    r"(?:\(\s*(?:本题\s*)?\d+(?:\.\d+)?\s*分\s*\)))\s*[.:、]?\s*"
)
_DIRECTION = re.compile(
    r"增加|减少|增大|减小|增多|降低|升高|提高|下降|上升|升序|降序|大于|小于|最多|最少|最大|最小|"
    r"允许|禁止|开启|关闭|正确|错误|删除|添加|左移|右移|导入|导出|向左|向右|向上|向下|"
    r"加深|减淡|放大|缩小|启用|停用|顺时针|逆时针|上限|下限|至少|至多|优点|缺点"
)


_CAPTION = re.compile(
    r"^([\w\s·]{0,48}?(?:基础知识|操作基础|章节练习|基础练习题|在线练习|"
    r"期末考试|期中考试|试卷[一二三四五六七八九十]模|随堂测试|单元测试|模拟试卷|模拟试题|课程练习|相关试题|练习题|入门|标题栏))"
    r"(?!的|中|与|和|是|有|是否|包括|属于)\s*(?:[-·|]\s*)?"
)


def query_core(text):
    text = capture_text(unicodedata.normalize("NFKC", text)).strip()
    # OCR sometimes joins the title, question number, type and points on
    # one line. Strip only explicit prefixes, never all numbers/punctuation.
    title = _TITLE.match(text)
    if title:
        prefix = re.sub(r"(?:19|20)\d{2}年?", "", title["title"])
        if not (
            _NEGATIVE.search(prefix)
            or _CRITICAL.search(prefix)
            or _DIRECTION.search(prefix)
        ):
            text = text[title.end() :].lstrip()
    for _ in range(5):
        before = text
        text = _LABEL.sub("", _LEAD.sub("", text))
        heading = _CAPTION.match(text)
        if (
            heading
            and not _NEGATIVE.search(heading[1])
            and len(text) - heading.end() >= 4
        ):
            text = text[heading.end() :]
        if before == text:
            break
    return core(text)


def _terms(s):
    # Bigrams still overlap after one misread character. Bound work on
    # unusually long material, which can still hit the exact index.
    return {s[i : i + 2] for i in range(len(s) - 1)}


def _flags(s):
    return (_NEGATIVE.findall(s), _CRITICAL.findall(s), _DIRECTION.findall(s))


def _option_text(s):
    return typography(unicodedata.normalize("NFKC", s)).casefold()


def _local(query, stored, evidence):
    """Look for a distinctive *local* run even with junk at either edge.

    A literal match needs a clean boundary on both sides. For a fuzzy
    alignment, count only internal edits and keep the entire critical context.
    The second return value marks borderline candidates for model confirmation.
    """
    if not query or not stored:
        return 0, False
    direct = stem_score(query, stored)
    if direct:
        if query not in stored and _flags(query) != _flags(stored):
            return 0, False
        return direct, False
    if len(query) < 4 or len(_GENERIC.sub("", query)) < 2:
        return 0, False
    if _flags(query) != _flags(stored):
        return 0, False
    if stored in query and len(_GENERIC.sub("", stored)) >= 4:
        # Avoid treating a different longer question as a title.
        if len(stored) >= 8 or evidence >= 2:
            suffix = query.partition(stored)[2]
            return (0.78, True) if len(suffix) > 2 else (0.958, False)
    if max(len(query), len(stored)) > 512:
        return 0, False
    matcher = SequenceMatcher(None, query, stored, autojunk=False)
    anchor = matcher.find_longest_match()
    n = anchor.size
    if n < (3 if evidence >= 2 else 4):
        return 0, False
    run = query[anchor.a : anchor.a + n]
    if len(_GENERIC.sub("", run)) < (2 if evidence else 4):
        return 0, False
    # Align both strings at the longest anchor. Accept missing prefix/suffix
    # and excess window chrome, but not two unrelated sentences sharing a noun.
    left = min(anchor.a, anchor.b)
    right = min(len(query) - anchor.a - n, len(stored) - anchor.b - n)
    if left + right == 0 and n >= (5 if evidence >= 2 else 8):
        if len(query) - anchor.a - n > 2:
            return 0.77, True
        return 0.88 + 0.06 * n / len(stored), False
    start, stop = anchor.a - left, anchor.a + n + right
    fragment = query[start:stop]
    target = stored[anchor.b - left : anchor.b + n + right]
    ratio = SequenceMatcher(None, fragment, target, autojunk=False).ratio()
    # A title and a cropped tail can coexist. Length alone must not be
    # mistaken for evidence that the differing words are just OCR noise.
    if len(fragment) >= 8 and ratio >= 0.88:
        return 0.78 + 0.15 * ratio, False
    if len(fragment) >= 10 and ratio >= 0.80 and n >= 4:
        return 0.66 + 0.15 * ratio, True
    if n >= 7 and n / min(len(query), len(stored)) >= 0.50:
        return 0.65 + 0.16 * ratio, True
    if evidence >= 2 and (ratio >= 0.72 or n >= 5):
        return 0.76 + 0.10 * ratio, ratio < 0.82
    return 0, False


@dataclass
class _Entry:
    row_id: int
    bank: int
    question: Question
    result: dict
    text: str
    options: tuple
    key: list


def _compare_options(query, screen, values, item):
    """Return a safe answer projection. A subset cannot establish page order."""
    old = item.question
    if not values:
        return old, bool(old.options), bool(old.options), 0
    if len(values) > len(old.options):
        return None
    if screen == item.key and not isinstance(query, PartialQuery):
        return (
            old.model_copy(update={"options": query.options}),
            False,
            False,
            len(values),
        )
    if old.type == "judge":
        return None
    # No reordering on '以上', 'A 和 B', etc. A fragment does not establish
    # the references required to interpret these questions.
    if order_sensitive(old) or order_sensitive(query):
        return None
    remaining = set(range(len(item.options)))
    exact = 0
    for value in values:
        slots = [i for i in remaining if item.options[i] == value]
        if slots:
            exact += 1
        elif 3 <= len(value) <= 128:
            slots = [
                i
                for i in remaining
                if _flags(value) == _flags(item.options[i])
                and (
                    item.options[i].startswith(value)
                    or (
                        len(value) >= 5
                        and abs(len(value) - len(item.options[i])) <= 1
                        and SequenceMatcher(
                            None, value, item.options[i], autojunk=False
                        ).ratio()
                        >= 0.82
                    )
                )
            ]
        if len(slots) != 1:
            return None
        remaining.remove(slots[0])
    if not exact or exact < len(values) - 1:
        return None
    return old, True, True, exact


class QuestionIndex:
    """A searchable snapshot. Rebuilt on changes, not on every screenshot."""

    def __init__(self, rows):
        self.entries = []
        self.terms = defaultdict(list)
        self.options = defaultdict(list)
        self.exact = defaultdict(list)
        for row in rows:
            q = Question.model_validate_json(row["question"])
            text = core(q.stem)
            values = tuple(map(_option_text, q.options))
            idx = len(self.entries)
            self.entries.append(
                _Entry(
                    row["id"],
                    row["bank"],
                    q,
                    json.loads(row["result"]),
                    text,
                    values,
                    option_key(q),
                )
            )
            self.exact[row["exact"]].append(idx)
            for term in _terms(text):
                self.terms[term].append(idx)
            for value in set(values):
                self.options[value].append(idx)
        self.weights = {
            term: 1 + log((len(self.entries) + 1) / (1 + len(indices)))
            for term, indices in self.terms.items()
        }

    def _rank(self, needle, values, bank):
        votes = defaultdict(float)
        for term in _terms(needle):
            indices = self.terms.get(term)
            if indices:
                weight = self.weights[term]
                for idx in indices:
                    votes[idx] += weight
        for value in set(values):
            indices = self.options.get(value)
            if indices:
                weight = 3 * (1 + log((len(self.entries) + 1) / (len(indices) + 1)))
                for idx in indices:
                    votes[idx] += weight
        if bank:
            votes = {i: v for i, v in votes.items() if self.entries[i].bank == bank}
        return nlargest(48, votes, key=votes.get), votes

    def find(self, bank, query, *, verify_edits=False):
        inferred = (
            isinstance(query, Question) and query.inferred and query.type == "single"
        )
        if isinstance(query, Question):
            variants = [query]
            if inferred:
                variants = [
                    query.model_copy(update={"type": kind, "inferred": False})
                    for kind in ("single", "multi")
                ]
            found = []
            for page in variants:
                for i in self.exact.get(fingerprint(page), ()):
                    x = self.entries[i]
                    if not bank or x.bank == bank:
                        found.append(
                            Match(
                                page,
                                project(page, x.result),
                                1.0,
                                False,
                                x.bank,
                                x.row_id,
                            )
                        )
            if found:
                if any(
                    x.result["answers"] != found[0].result["answers"] for x in found[1:]
                ):
                    raise AmbiguousStem()
                return found[0]
        needle = query_core(query.stem)
        values = tuple(map(_option_text, query.options))
        screen = option_key(query) if values else None
        ranked, votes = self._rank(needle, values, bank)
        kind = query.kind if isinstance(query, PartialQuery) else query.type
        candidates = []
        for idx in ranked:
            item = self.entries[idx]
            old = item.question
            if (
                (values or isinstance(query, (StemQuery, PartialQuery)))
                and kind not in ("stem", old.type)
                and not (inferred and old.type == "multi")
            ):
                continue
            if old.type == query.type == "blank" and old.blanks != query.blanks:
                continue
            projection = _compare_options(query, screen, values, item)
            if projection is None:
                continue
            target, bank_order, text_only, evidence = projection
            score, check = _local(needle, item.text, evidence)
            if not score:
                if (
                    len(needle) >= 4
                    or evidence < 3
                    or _flags(needle) != _flags(item.text)
                ):
                    continue
                # Three or more exact, distinctive options can identify a
                # heavily clipped question. Common yes/no choices cannot.
                if sum(len(x) for x in values) < 6 or not any(
                    len(self.options.get(x, ())) <= 3 for x in values
                ):
                    continue
                score = 0.83
            # A one-character OCR edit can also be a real change of subject.
            # When a model is available, verify these in the same call as the
            # independent answer. Literal crops keep the immediate fast path.
            if verify_edits and (needle not in item.text or evidence < len(values)):
                check = True
            if values and evidence == len(values):
                score += 0.008 * min(3, evidence)
            if old.type == kind and not inferred:
                score += 0.003
            try:
                result = project(target, item.result)
            except ValueError:
                continue
            hit = Match(
                target,
                result,
                min(0.999, score),
                bank_order,
                item.bank,
                item.row_id,
                text_only,
            )
            candidates.append((hit, check, votes[idx]))
        if not candidates:
            return None
        candidates.sort(key=lambda c: (c[0].score, c[2]), reverse=True)
        best, check, _ = candidates[0]
        if len(votes) > len(ranked) and votes[ranked[-1]] == candidates[0][2]:
            raise AmbiguousStem()
        near = [best]
        for other, _, _ in candidates[1:]:
            if best.score - other.score > 0.045:
                break
            if (
                other.question == best.question
                and other.result["answers"] != best.result["answers"]
            ):
                raise AmbiguousStem()
            if (
                other.result["answers"] != best.result["answers"]
                or other.question.options != best.question.options
            ):
                near.append(other)
        if len(near) > 1 or check:
            # If the visible text supports every candidate equally, there is
            # no principled tie-breaker even for the model.
            indistinguishable = len(near) > 1 and all(
                needle in core(h.question.stem) for h in near
            )
            if indistinguishable or len(near) > 5:
                raise AmbiguousStem()
            raise AmbiguousStem(near)
        return best


def same_answer(q, bank, ai):
    # Choice and judgment answers have already been mapped to the page.
    if q.options:
        return bank == ai

    def normalize(value):
        value = unicodedata.normalize("NFKC", value)
        return typography(value).rstrip("。").strip()

    # Positions of blanks matter. Do not sort them or ignore signs and units.
    return list(map(normalize, bank)) == list(map(normalize, ai))
