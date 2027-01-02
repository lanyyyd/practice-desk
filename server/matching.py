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
    def __init__(self, candidates=(), *, conflict=False):
        if conflict:
            message = "同题答案冲突，请补全选项或核对题库"
        elif len(candidates) == 1:
            message = "匹配依据不足，请补充题干或选项"
        else:
            message = "多道题同样匹配，请补充题干或选项"
        super().__init__(message)
        self.candidates = candidates
        self.conflict = conflict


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

# A cropped line from the preceding answer can end immediately before the
# next question number. The desktop OCR may concatenate the two lines.
_PREVIOUS_TAIL = re.compile(
    r"^(?P<tail>[^。.!！?？\r\n]{1,16})(?:。|(?<![A-Za-z])\.)\s*"
    r"(?:第\s*\d{1,4}\s*题[.:、]?|\d{1,3}\s*[.、。)](?!\d)|\(\d{1,3}\))\s*"
)
_SHORT_START = r"(?:请\s*)?(?:简述|概述|试述|简要(?:说明|分析|描述)|谈谈)"
# OCR can lose the period after a serial. Require an explicit short-answer
# instruction immediately after it, so a format like MP4 or H.264 survives.
_SHORT_SERIAL = re.compile(
    rf"^(?:(?P<tail>[^。.!！?？\r\n\d]{{1,16}}?)(?:(?<=[\u3400-\u9fff])|。|(?<![A-Za-z])\.|\s)\s*)?"
    rf"\d{{1,3}}(?:\s*[.:、。)])?\s*(?={_SHORT_START})"
)
_QUESTION_WORD = re.compile(
    r"请|简述|说明|分析|问答|回答|下列|以下|什么|如何|哪|是否|为什么|谈谈|试述"
)


def _query_body(text):
    text = capture_text(unicodedata.normalize("NFKC", text)).strip()
    tail = _PREVIOUS_TAIL.match(text) or _SHORT_SERIAL.match(text)
    if tail:
        prefix, rest = tail["tail"] or "", text[tail.end() :]
        # Keep actual questions, numbered lists, units and critical context.
        if (
            len(rest) >= 8
            and not _QUESTION_WORD.search(prefix)
            and not any(_flags(prefix))
            and not _LEAD.match(rest)
        ):
            text = rest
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
    return text


def query_core(text):
    return core(_query_body(text))


def complete_short_instruction(text):
    body = _query_body(text)
    return bool(
        body.endswith(("。", "?", "."))
        and re.match(_SHORT_START, body)
        and len(core(body)) >= 10
    )


def _stem_key(text):
    """Keep actual wording, symbols and values, unlike a fuzzy search key."""
    text = typography(_LEAD.sub("", unicodedata.normalize("NFKC", text)))
    return re.sub(r"(?<=[\u3400-\u9fff]) +| +(?=[\u3400-\u9fff])", "", text)


def supports_short_hint(query, hit):
    """Only supplement a partial transcription with exact OCR of this upload."""
    if not hit or hit.score != 1.0 or hit.question.type != "short" or query.options:
        return False
    if isinstance(query, PartialQuery):
        if query.kind not in ("stem", "short"):
            return False
    elif not isinstance(query, StemQuery) or query.type != "stem" or query.complete:
        return False
    part = _stem_key(_query_body(query.stem))
    whole = _stem_key(hit.question.stem)
    return (
        len(_GENERIC.sub("", core(part))) >= 6
        and part in whole
        and stem_score(core(part), core(whole)) > 0
    )


def _terms(s):
    # Bigrams still overlap after one misread character. Bound work on
    # unusually long material, which can still hit the exact index.
    return {s[i : i + 2] for i in range(len(s) - 1)}


def _flags(s):
    return (_NEGATIVE.findall(s), _CRITICAL.findall(s), _DIRECTION.findall(s))


def _option_text(s):
    return typography(unicodedata.normalize("NFKC", s)).casefold()


def _answer_key(entry):
    """Compare choice texts across banks without assuming a page order."""
    q = entry.question
    answers = entry.result["answers"]
    if q.type not in ("single", "multi"):
        return tuple(answers)

    def clean(value):
        # e.g. "MP4（H.264）" and "MP4 (H.264)". Keep case, operators,
        # decimal points, and whitespace inside values or between words.
        value = value.replace("（", "(").replace("）", ")")
        return re.sub(r"\s+(?=[()])|(?<=\()\s+", "", value)

    if len(set(map(clean, q.options))) != len(q.options):
        # The formatting itself distinguishes options on this page.
        return ("literal", *sorted(answers))
    return ("formatted", *sorted(map(clean, answers)))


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
        self.stems = defaultdict(list)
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
            self.stems[_stem_key(q.stem)].append(idx)
            for term in _terms(text):
                self.terms[term].append(idx)
            for value in set(values):
                self.options[value].append(idx)
        self.weights = {
            term: 1 + log((len(self.entries) + 1) / (1 + len(indices)))
            for term, indices in self.terms.items()
        }
        self.short_versions = []
        self.conflicts = set()
        for indices in self.stems.values():
            if len(indices) > 1:
                self._index_versions(indices)

    def _index_versions(self, indices):
        """Group references without modifying the import keys or source data."""
        shorts = []
        objective = defaultdict(list)
        for idx in indices:
            item = self.entries[idx]
            q = item.question
            if q.type == "short":
                shorts.append(idx)
                continue
            # A strict fingerprint can differ just because the page has a
            # number or extra spaces. Such differences cannot resolve opposite
            # answers to the same options. Single-bank scope remains separate.
            for scope in (0, item.bank):
                objective[scope, q.type, q.blanks, tuple(item.key)].append(item)
        if len(shorts) > 1:
            self.short_versions.append(shorts)
        for (scope, *_), items in objective.items():
            if len(items) > 1 and len({_answer_key(x) for x in items}) > 1:
                self.conflicts.update((scope, x.row_id) for x in items)

    def _rank(self, needle, values, bank, preferred_bank=0):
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
        # Keep a single reference even for cropped prompts. Collapse before
        # the shortlist limit so duplicates cannot displace a different topic.
        for versions in self.short_versions:
            present = [i for i in versions if i in votes]
            if len(present) > 1:
                keep = min(
                    present,
                    key=lambda i: self._priority(self.entries[i], preferred_bank),
                )
                for i in present:
                    if i != keep:
                        del votes[i]
        return nlargest(48, votes, key=votes.get), votes

    @staticmethod
    def _priority(item, preferred_bank):
        return item.bank != preferred_bank, item.row_id

    def _difference(self, entries, bank):
        first = entries[0]
        q = first.question
        if len(entries) <= 1:
            return None
        if any((bank, item.row_id) in self.conflicts for item in entries):
            return "conflict"
        if any(
            item.question.type != q.type or item.question.blanks != q.blanks
            for item in entries[1:]
        ):
            return "type"
        answer = _answer_key(first)
        for item in entries[1:]:
            if _answer_key(item) != answer:
                return "references" if q.type == "short" else "options"
            if item.question.options != q.options and (
                order_sensitive(item.question) or order_sensitive(q)
            ):
                return "options"
        return None

    def review_groups(self):
        """Admin-only diagnostics, with the same rules as a global lookup."""
        for group in self.stems.values():
            if len(group) > 1:
                items = [self.entries[i] for i in group]
                reason = self._difference(items, 0)
                if reason:
                    yield reason, items

    def _full_stem(self, bank, preferred_bank, key, kind, blanks):
        """Resolve an entire visible stem before considering shorter overlaps."""
        found = []
        for idx in self.stems.get(key, ()):
            item = self.entries[idx]
            if bank and item.bank != bank:
                continue
            if kind not in ("stem", item.question.type):
                continue
            if blanks and blanks != item.question.blanks:
                continue
            found.append(item)
        if not found:
            return None
        reason = self._difference(found, bank)
        if reason and reason != "references":
            raise AmbiguousStem(conflict=reason == "conflict")
        # These are alternate reference texts for the same short-answer
        # prompt. Pick a stable source, never change the underlying records.
        chosen = min(found, key=lambda x: self._priority(x, preferred_bank))
        q = chosen.question
        # Without page options the answer is text only, even when all the
        # matching banks agree but their distractors or option orders differ.
        return Match(
            q,
            project(q, chosen.result),
            1.0,
            bool(q.options),
            chosen.bank,
            chosen.row_id,
            bool(q.options),
        )

    def find(self, bank, query, *, verify_edits=False, preferred_bank=0):
        inferred = (
            isinstance(query, Question) and query.inferred and query.type == "single"
        )
        if isinstance(query, Question) and query.type != "short":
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
                        if (bank, x.row_id) in self.conflicts:
                            raise AmbiguousStem(conflict=True)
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
        body = _query_body(query.stem)
        needle = core(body)
        kind = query.kind if isinstance(query, PartialQuery) else query.type
        if not query.options and (
            kind == "short" or len(_GENERIC.sub("", needle)) >= 2
        ):
            # Prefer an intact original if what looks like a heading is
            # actually part of a stored question.
            keys = dict.fromkeys((_stem_key(query.stem), _stem_key(body)))
            for key in keys:
                if key:
                    hit = self._full_stem(bank, preferred_bank, key, kind, query.blanks)
                    if hit:
                        return hit
        values = tuple(map(_option_text, query.options))
        screen = option_key(query) if values else None
        ranked, votes = self._rank(needle, values, bank, preferred_bank)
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
        if not values and re.match(_SHORT_START, needle):
            # A visible instruction is evidence. For a literal short-answer
            # crop, do not let a near match on the software name alone turn
            # unrelated choice/fill-in questions into competing candidates.
            literal = [c for c in candidates if needle in core(c[0].question.stem)]
            if any(c[0].question.type == "short" for c in literal):
                candidates = literal
        candidates.sort(key=lambda c: (c[0].score, c[2]), reverse=True)
        best, check, _ = candidates[0]
        if (bank, best.row_id) in self.conflicts:
            raise AmbiguousStem(conflict=True)
        if len(votes) > len(ranked) and votes[ranked[-1]] == candidates[0][2]:
            raise AmbiguousStem()
        near = [best]
        for other, _, _ in candidates[1:]:
            if best.score - other.score > 0.045:
                break
            if (bank, other.row_id) in self.conflicts:
                raise AmbiguousStem(conflict=True)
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
