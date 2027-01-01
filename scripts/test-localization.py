"""Audit UI resource coverage without inspecting or translating user content."""
import json
import re
from pathlib import Path

root = Path(__file__).resolve().parent.parent
languages = {"en", "zh-CN", "ja", "fr", "es"}
desktop_locales = root / "src/RelaxDesk.Core/Localization/Locales"


def unique_properties(pairs):
    result = {}
    for key, value in pairs:
        assert key not in result, ("duplicate JSON property", key)
        result[key] = value
    return result


packs = {}
topics = {}
display_names = {}
for path in sorted(desktop_locales.glob("*.json")):
    code, topic = path.stem.split(".", 1)
    pack = json.loads(path.read_text(encoding="utf-8"), object_pairs_hook=unique_properties)
    assert pack["code"] == code and topic, path
    assert pack["displayName"] == display_names.setdefault(code, pack["displayName"]), path
    entries = pack["strings"]
    combined = packs.setdefault(code, {})
    assert not combined.keys() & entries.keys(), (path, "duplicate translation key")
    combined.update(entries)
    topics.setdefault(code, {})[topic] = set(entries)

keys = set(packs["en"])
assert set(packs) == languages
for code, entries in packs.items():
    assert set(entries) == keys, f"Resource keys differ: {code}"
    assert topics[code] == topics["en"], f"Resource topics differ: {code}"
    for key, text in entries.items():
        assert text.strip(), (code, key)
        slots = lambda value: sorted(re.findall(r"(?<!\{)\{\d+(?:,[^:}]+)?(?::[^}]+)?\}", value))
        assert slots(text) == slots(packs["en"][key]), (code, key, "format placeholders")

# UI source trees that must never embed CJK copy. Benchmark sample text and
# verification fixtures are deliberate content, not product copy.
areas = [
    "RelaxDesk.Viewer", "RelaxDesk.Viewer.Desktop", "RelaxDesk.HostShell", "RelaxDesk.Windows", "RelaxDesk.Core",
    "RelaxDesk.Service", "RelaxDesk.ElevatedInput", "SharedUI", "RelaxDesk.Host",
    "RelaxDesk.Session",
]
files = 0
for area in areas:
    for path in (root / "src" / area).rglob("*"):
        if path.suffix not in {".cs", ".xaml"} or any(part in path.parts for part in ("obj", "bin", "Verification", "Localization")):
            continue
        if path.name in {"OfficeTextQuality.cs", "OfficeTextQuality.Rendering.cs", "DesktopFileContracts.cs"}:
            continue
        source = path.read_text(encoding="utf-8-sig")
        files += 1
        for number, line in enumerate(source.splitlines(), 1):
            if re.search(r"[\u4e00-\u9fff]", line):
                raise AssertionError(f"Unlocalized CJK text: {path.relative_to(root)}:{number}")
        references = re.findall(r'\{ui:Loc ([\w.-]+)\}|Strings\.(?:Get|Format)\("([\w.-]+)"\s*(?:,|\))', source)
        for pair in references:
            key = pair[0] or pair[1]
            assert key in keys, (path, "missing resource", key)

# Clipboard paste copy is composed from a shared key prefix; verify every
# suffix used by its local helper rather than letting the prefix hide typos.
paste_source = (root / "src/RelaxDesk.Viewer/Clipboard/ClipboardPasteWindow.cs").read_text(encoding="utf-8-sig")
for suffix in set(re.findall(r'\bText\("([A-Za-z][\w]*)"\)', paste_source)):
    assert f"Ui.ClipboardPaste.{suffix}" in keys, ("ClipboardPasteWindow.cs", "missing resource", suffix)

# XAML may keep the brand, standard technical abbreviations and units inline.
# Every other visible literal must come from the resource packs.
xaml_allowed = {"RelaxDesk", "TCP", "UDP", "CBR", "RTT —"}
xaml_unit = re.compile(r"^\d+ (?:MiB|KiB)/s$")
for path in (root / "src").rglob("*.xaml"):
    if any(part in path.parts for part in ("obj", "bin", "Verification")):
        continue
    source = path.read_text(encoding="utf-8-sig")
    for number, line in enumerate(source.splitlines(), 1):
        for value in re.findall(r'\b(?:Text|Content|Header|ToolTip|Description)="([^"{]+)"', line):
            value = value.strip()
            if not re.search(r"[A-Za-z]", value) or value.startswith("&#"):
                continue
            assert value in xaml_allowed or xaml_unit.match(value), (
                f"Hardcoded XAML text: {path.relative_to(root)}:{number}: {value}")

# Android uses the same five independent JSON packs and runtime lookups.
android = root / "src/RelaxDesk.Android"
android_packs = {}
android_topics = {}
for path in sorted((android / "Assets/Locales").glob("*.json")):
    code, topic = path.stem.split(".", 1)
    entries = json.loads(path.read_text(encoding="utf-8"), object_pairs_hook=unique_properties)
    assert topic and entries, path
    combined = android_packs.setdefault(code, {})
    assert not combined.keys() & entries.keys(), (path, "duplicate Android translation key")
    combined.update(entries)
    android_topics.setdefault(code, {})[topic] = set(entries)
android_keys = set(android_packs["en"])
assert set(android_packs) == languages
for code, entries in android_packs.items():
    assert set(entries) == android_keys, f"Android resource keys differ: {code}"
    assert android_topics[code] == android_topics["en"], f"Android resource topics differ: {code}"
    for key, text in entries.items():
        assert text.strip(), (code, key)
        slots = lambda value: sorted(re.findall(r"\{\d+(?:,[^:}]+)?(?::[^}]+)?\}", value))
        assert slots(text) == slots(android_packs["en"][key]), (code, key, "format placeholders")

android_files = 0
for path in android.rglob("*.cs"):
    if any(part in path.parts for part in ("obj", "bin", "Localization")):
        continue
    source = path.read_text(encoding="utf-8-sig")
    android_files += 1
    for number, line in enumerate(source.splitlines(), 1):
        if re.search(r"[\u4e00-\u9fff]", line):
            raise AssertionError(f"Unlocalized Android CJK text: {path.relative_to(root)}:{number}")
        for call in re.finditer(r"AndroidStrings\.(?:Get|Format)\(([^;\n]*?)\)", line):
            # Only the first argument is a key. Later arguments may contain date formats.
            argument = call.group(1).split(",", 1)[0]
            for match in re.finditer(r'"([\w.]+)"', argument):
                key = match.group(1)
                if argument[match.end():].lstrip().startswith("+"):
                    assert any(k.startswith(key) for k in android_keys), (path, "missing Android prefix", key)
                else:
                    assert key in android_keys, (path.relative_to(root), "missing Android resource", key)

android_literals_allowed = {"RelaxDesk", "⋮", "‹", "1:1", "🔊", "PC"}
for path in (android / "Resources/layout").glob("*.xml"):
    source = path.read_text(encoding="utf-8-sig")
    for number, line in enumerate(source.splitlines(), 1):
        if re.search(r"[\u4e00-\u9fff]", line):
            raise AssertionError(f"Unlocalized Android layout text: {path.relative_to(root)}:{number}")
        for value in re.findall(r'android:text="([^"]*)"', line):
            assert value in android_literals_allowed, (
                f"Hardcoded Android layout text: {path.relative_to(root)}:{number}: {value}")

# The Inno Setup installer keeps translations in [CustomMessages]; no CJK copy
# may remain in tasks, run entries, or installer code outside that section.
installer = root / "packaging/installer/RelaxDesk.iss"
installer_lines = installer.read_text(encoding="utf-8-sig").splitlines()
section = None
messages = {}
for number, line in enumerate(installer_lines, 1):
    stripped = line.strip()
    if stripped.startswith("[") and stripped.endswith("]"):
        section = stripped
        continue
    if section == "[CustomMessages]":
        match = re.match(r"^(\w+)\.(\w+)=(.*)$", stripped)
        if match:
            messages.setdefault(match.group(2), {})[match.group(1)] = match.group(3)
    elif re.search(r"[\u4e00-\u9fff]", line):
        raise AssertionError(f"Unlocalized installer text: {installer.relative_to(root)}:{number}")
installer_languages = {"english", "chinesesimplified", "japanese", "french", "spanish"}
assert messages, "Installer custom messages are missing"
for key, translations in messages.items():
    assert set(translations) == installer_languages, (key, "installer languages", sorted(translations))
    for code, text in translations.items():
        assert text.strip(), (key, code)
        slots = lambda value: sorted(re.findall(r"%\d+", value))
        assert slots(text) == slots(translations["english"]), (key, code, "installer placeholders")

print(
    f"PASS localization audit: {files} desktop and {android_files} Android source files, "
    f"{len(keys)} desktop and {len(android_keys)} Android messages in five languages, "
    f"{len(messages)} installer messages in five languages; no unlocalized UI text or missing literal resource keys"
)
