"""Проверка канонических схем (этап 2А, запускается в CI).

1. Каждая схема в docs/architecture/schemas корректна (Draft 2020-12).
2. Каждый пример в schemas/examples проходит свою схему.
3. Каждая строка ожидаемого вывода эталонов декодеров
   (tests/QuantumBook.MarketData.Tests/Golden/*.expected.jsonl) проходит свою схему:
   так декодеры C# и схемы не расходятся молча.
4. Отрицательная проверка: цена с экспонентой и лишнее поле отклоняются.

Запуск: python scripts/check_schemas.py [папка_схем] [папка_эталонов]
"""
import glob
import json
import os
import sys

from jsonschema import Draft202012Validator
from referencing import Registry, Resource

if hasattr(sys.stdout, "reconfigure"):
    sys.stdout.reconfigure(encoding="utf-8")  # консоль Windows: русский текст без ошибок кодировки

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SCHEMAS = sys.argv[1] if len(sys.argv) > 1 else os.path.join(ROOT, "docs", "architecture", "schemas")
GOLDEN = sys.argv[2] if len(sys.argv) > 2 else os.path.join(ROOT, "tests", "QuantumBook.MarketData.Tests", "Golden")

BY_TYPE = {
    "trade": "trade", "book_delta": "book", "book_snapshot": "book", "funding": "funding",
    "open_interest": "open-interest", "liquidation": "liquidation", "candle": "candle", "quality": "quality",
}


def load(path):
    with open(path, encoding="utf-8") as f:
        return json.load(f)


schemas = {}
for f in sorted(glob.glob(os.path.join(SCHEMAS, "*.schema.json"))):
    s = load(f)
    Draft202012Validator.check_schema(s)
    schemas[os.path.basename(f)] = s
registry = Registry().with_resources([(s["$id"], Resource.from_contents(s)) for s in schemas.values()])
validators = {name: Draft202012Validator(s, registry=registry) for name, s in schemas.items()}
print(f"схем: {len(schemas)}")


def check(doc):
    name = (BY_TYPE[doc["type"]] if "type" in doc else "instrument") + ".schema.json"
    return [f"{'/'.join(map(str, e.absolute_path)) or '(корень)'}: {e.message}" for e in validators[name].iter_errors(doc)]


bad = 0
for f in sorted(glob.glob(os.path.join(SCHEMAS, "examples", "*.json"))):
    errs = check(load(f))
    print(("OK   " if not errs else "ОШИБ ") + "пример " + os.path.basename(f), *errs[:3])
    bad += bool(errs)

lines = 0
for f in sorted(glob.glob(os.path.join(GOLDEN, "*.expected.jsonl"))):
    with open(f, encoding="utf-8") as fh:
        rows = [(i, json.loads(line)) for i, line in enumerate(fh, 1) if line.strip()]
    errs = [f"строка {i}: {m}" for i, doc in rows for m in check(doc)]
    lines += len(rows)
    print(("OK   " if not errs else "ОШИБ ") + f"эталон {os.path.basename(f)} ({len(rows)} строк)", *errs[:3])
    bad += bool(errs)
if lines == 0:
    print("ОШИБ эталоны не найдены:", GOLDEN)
    bad += 1

neg = load(os.path.join(SCHEMAS, "examples", "trade-bybit.json"))
neg["price"] = "5.967e4"
neg["extra"] = 1
neg_errs = check(neg)
print("отрицательная проверка (цена с экспонентой и лишнее поле отклонены):", "OK" if len(neg_errs) >= 2 else "ОШИБ")
bad += len(neg_errs) < 2

print("итого:", "всё верно" if bad == 0 else f"ошибок: {bad}")
sys.exit(1 if bad else 0)
