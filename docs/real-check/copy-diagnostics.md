# Copy diagnostics

**What it does:** puts a status report for a public bug report on the clipboard.

**Ways in:** gear, **General**, **Copy diagnostics** at the bottom.

**Try it** (`run` stands for `python docs/real-check/walk.py run <folder>`)

1. `run flyout wait:9 click:330,23 click:217,533 clip`
   - First the version, the Windows version, the source and the style.
   - Then every provider with its plan, age, limits and failures.
   - Several accounts of one provider read "Codex 1" and "Codex 2".
2. The same with T3 Code as the source: `run flyout click:330,23 click:326,455 click:26,23 wait:9 click:330,23 click:217,533 clip`
   - None of the account names from T3 Code may appear, and a failed T3 Code account shows only the kind of failure.

**Stand-ins:** the unit test "Diagnostics: ..." builds the report from made-up accounts with telling names.

**Traps**

- Only a run with `clip` has a clipboard of its own. Without it the test copy shares the clipboard with the person at the PC, so don't press the button there.
- In a run with `clip` Windows draws nothing, so pictures would be black. The script refuses `clip` and `shot` together.
