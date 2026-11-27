---
description: Open the demo report that ships with the pbi-desktop plugin in Power BI Desktop and refresh it. Use when the user asks to open, try or test the demo report, or wants a first test of the pbi-desktop tools.
---

The plugin ships a small demo report (PBIP). Its data is built into the model,
so it needs no data source and no credentials. Its path on the Mac is:

`${CLAUDE_PLUGIN_ROOT}/examples/Demo/Demo.pbip`

Steps:

1. `open_pbip` closes every running Power BI Desktop first, with "Don't save".
   If Desktop may already have another file open with unsaved changes, ask the
   user before you go on, or pass `keepOthers: true`.
2. Call `open_pbip` with `path` set to the path above. Desktop may show a
   "files were changed externally" banner. It is harmless.
3. Call `refresh`. Success: `Refresh succeeded in N s`.
4. Call `screenshot`. Expected: a card that shows 500 (Total Amount) and a
   Region slicer with North and South.
5. If the user wants a query: `dax_query` with `EVALUATE Sales` returns 4 rows.

Tell the user the result in one or two sentences, and show the path above so
they can open the demo again later.
