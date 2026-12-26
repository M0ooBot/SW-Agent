import unittest

import sw_user_options as options


class UserOptionsTests(unittest.TestCase):
    def test_reads_every_option_of_every_year_from_the_current_user(self):
        scripts = []

        values = options.read(lambda script: scripts.append(script) or "1\n")

        self.assertEqual(len(values), len(options.OPTIONS) * len(options.YEARS))
        self.assertEqual(set(values.values()), {"1"})
        self.assertTrue(all("HKCU:\\Software\\SolidWorks\\SOLIDWORKS 20" in script for script in scripts))
        self.assertFalse(any("Set-ItemProperty" in script for script in scripts))

    def test_names_only_what_changed_with_both_values(self):
        name = "input dimension value on create"
        before = {("2024", name): "1", ("2026", name): "1"}

        lines = options.changed(before, {("2024", name): "0", ("2026", name): "1"})

        self.assertEqual(len(lines), 1)
        self.assertIn("SOLIDWORKS 2024", lines[0])
        self.assertIn("was '1' and is now '0'", lines[0])


if __name__ == "__main__":
    unittest.main()
