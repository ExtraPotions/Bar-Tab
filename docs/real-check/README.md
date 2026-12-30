# Real check

What to try in the real app before calling a change done. One page per feature.

**Start**

- `python docs/real-check/walk.py build` makes a native test copy from the files in this repository. It needs the build tools from the main README.
- `python docs/real-check/walk.py run <folder> <steps>` opens it, clicks through it, saves pictures and closes it again.
- Right build: the General tab shows the version, and the script prints the commit (`-dirty` means uncommitted changes).
- The test copy stays apart from the installed one: its own data folder, autostart name and single-instance name, on a hidden desktop. Every run is a first start.

**Never**

- Press **Use reset**. It spends a real reset of the signed-in account.
- Save a real API key in the test copy.
- Test in the installed copy. The one exception is its own **Update** button after a release.

| Feature | Last tried | Build | Where | Result |
| --- | --- | --- | --- | --- |
| [Providers](providers.md) | 2026-12-30 | 1.1.6 before its release | test copy | works; a real Cursor account in T3 Code not seen |
| [Copy diagnostics](copy-diagnostics.md) | 2026-12-30 | 1.1.6 before its release | test copy | works |
| [Update](update.md) | 2026-12-29 | 1.1.4 to 1.1.5 | installed copy | works |
