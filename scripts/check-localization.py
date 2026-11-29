"""Check localized diagnostics without requiring the .NET runtime."""
from pathlib import Path
import re
import string
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
RES = ROOT / "src" / "SandForge.Domain" / "Resources"

def load(path):
    items = [(node.attrib["name"], node.findtext("value") or "") for node in ET.parse(path).findall("data")]
    assert len(items) == len(dict(items)), f"Duplicate keys: {path}"
    return dict(items)

ru, en = load(RES / "Diagnostics.resx"), load(RES / "Diagnostics.en.resx")
assert ru.keys() == en.keys(), f"Resource key mismatch: {ru.keys() ^ en.keys()}"
def slots(value):
    return sorted(field for _, field, _, _ in string.Formatter().parse(value) if field is not None)
for key in ru:
    assert ru[key].strip() and en[key].strip(), f"Empty resource {key}"
    assert slots(ru[key]) == slots(en[key]), f"Placeholder mismatch: {key}"
    assert not re.search("[А-Яа-яЁё]", en[key]), f"Russian in English resource: {key}"

errors = []
for project in ("SandForge.Core", "SandForge.Sandbox", "SandForge.Cli", "SandForge.Reporting"):
    for path in (ROOT / "src" / project).glob("*.cs"):
        code = path.read_text(encoding="utf-8")
        for match in re.finditer(r'DiagnosticText\.(?:Get|SecurityError)\("([^"]+)"', code):
            if match[1] not in ru:
                errors.append(f"{path.name}: unknown key {match[1]}")
        for match in re.finditer(r'DiagnosticText\.GetFor\([^,]+,\s*"([^"]+)"', code):
            if match[1] not in ru:
                errors.append(f"{path.name}: unknown key {match[1]}")
        if project in ("SandForge.Core", "SandForge.Sandbox"):
            for number, line in enumerate(code.splitlines(), 1):
                if re.search("[А-Яа-яЁё]", line):
                    errors.append(f"{path.name}:{number}: hardcoded Cyrillic in runtime code")
                if re.search(r'\b(?:throw new \w+Exception|errors\.Add|warnings\.Add)\(\$?"', line):
                    errors.append(f"{path.name}:{number}: hardcoded user-facing diagnostic")
assert not errors, "\n".join(errors)
print(f"OK: {len(ru)} RU/EN diagnostic keys, placeholder parity and runtime source guard")
