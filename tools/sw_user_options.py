"""Per-user SolidWorks options a test run can change, read from the registry and never written.

SolidWorks keeps them per Windows user and per version, so a disposable SolidWorks changes the user's own setting. A test
script reads them before it starts SolidWorks and compares after it has ended (SPEC/02: a test fails loudly if a preference
did not come back). Setting one back is for a person: Tools > Options in that SolidWorks.
"""

# name: (key below HKCU\Software\SolidWorks\SOLIDWORKS <year>, value)
OPTIONS = {
    "input dimension value on create": (r"General", "Input Value On Dimension Creation"),
    "load external references": (r"General\DontAskAgainOptions", "MSG_LOAD_EXTERNAL_DOC%*^%$&23112"),
}
YEARS = ("2024", "2026")


def key(year, subkey):
    return rf"HKCU\Software\SolidWorks\SOLIDWORKS {year}\{subkey}"


def read(run_powershell, years=YEARS):
    """{(year, name): value as text, "" when absent}. run_powershell(script) returns the script's output."""
    values = {}
    for year in years:
        for name, (subkey, value) in OPTIONS.items():
            path = key(year, subkey).replace("HKCU\\", "HKCU:\\")
            values[year, name] = run_powershell(
                f"(Get-ItemProperty -LiteralPath '{path}' -ErrorAction SilentlyContinue).'{value}'").strip()
    return values


def changed(before, after):
    """One line for each option that differs, with the exact key and both values."""
    lines = []
    for (year, name), old in before.items():
        new = after.get((year, name), "")
        if new != old:
            subkey, value = OPTIONS[name]
            lines.append(f"SOLIDWORKS {year} {name}: {key(year, subkey)} value '{value}' was '{old}' and is now '{new}'")
    return lines
