"""Read-only matching in one bank. Import fingerprints stay strict."""

import json
import re
import unicodedata
from dataclasses import dataclass
from difflib import SequenceMatcher

from .questions import Question, StemQuery, option_key, project, typography

_LEAD = re.compile(r"^(?:(?:第\s*\d+\s*题|\d{1,3}\s*[、:)]|\d{1,3}\.(?!\d))\s*)+")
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
    r"\d+(?:\.\d+)?(?:%|°c|km|cm|mm|kg|mg|ml|kb|mb|gb|tb|厘米|毫米|千米|公里|公斤|"
    r"毫升|分钟|小时|米|克|升|秒)?|[+*/%=<>≤≥≠×÷^−-]"
)


def core(stem):
    s = _LEAD.sub("", unicodedata.normalize("NFKC", stem).lower())
    s = re.sub(r"(?<!\d)\.|\.(?!\d)", "", s)
    s = re.sub(r"[^\w.+*/%=<>≤≥≠×÷^°−-]|_", "", s)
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


def match_rows(query, records):
    """Use the page order when available, otherwise recover the original question."""
    needle = core(query.stem)
    screen = option_key(query) if query.options else None
    matches = []
    for row in records:
        old = Question.model_validate_json(row["question"])
        if screen is not None:
            if old.type != query.type or option_key(old) != screen:
                continue
        elif isinstance(query, StemQuery) and query.type not in ("stem", old.type):
            continue
        if old.type == query.type == "blank" and old.blanks != query.blanks:
            continue
        score = stem_score(needle, core(old.stem))
        if not score:
            continue
        score *= 0.985
        if old.type == query.type:
            score += 0.005
        if typography(old.stem) == typography(query.stem):
            score += 0.01
        # Supplying the matched full stem to the solver avoids asking it to
        # guess the missing context. Never pass in the bank's answer.
        target = old.model_copy(update={"options": query.options}) if screen else old
        try:
            result = project(target, json.loads(row["result"]))
        except ValueError:
            continue
        matches.append(
            Match(target, result, score, bool(old.options and not query.options))
        )
    if not matches:
        return None
    matches.sort(key=lambda m: m.score, reverse=True)
    best = matches[0]
    for other in matches[1:]:
        # Without a type, very short shared phrases can point to e.g. a
        # fill-in and a choice exercise. Do not invent a letter in a tie.
        close = (
            query.type == "stem"
            and len(needle) < 6
            and best.question.type != other.question.type
            and best.score - other.score < 0.02
        )
        if (best.score == other.score or close) and (
            best.result["answers"] != other.result["answers"]
            or best.question.options != other.question.options
        ):
            raise AmbiguousStem("多道题同样匹配，请补充题干或选项")
    return best


class AmbiguousStem(ValueError):
    pass


def same_answer(q, bank, ai):
    # Choice and judgment answers have already been mapped to the page.
    if q.options:
        return bank == ai

    def normalize(value):
        value = unicodedata.normalize("NFKC", value)
        return typography(value).rstrip("。").strip()

    # Positions of blanks matter. Do not sort them or ignore signs and units.
    return list(map(normalize, bank)) == list(map(normalize, ai))
