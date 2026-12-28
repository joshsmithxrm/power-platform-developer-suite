# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

## [2.2.0] - Unreleased

## [2.1.3] - 2026-12-28

This release updates one library. It contains PPDS CLI 2.1.3, which uses a certificate file without copying it to the Windows key and certificate stores: see [the changelog of the CLI](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/CHANGELOG.md).

### Changed

- Updated `dompurify`, which cleans HTML before it is shown, to 3.5.2.

## [2.1.2] - 2026-12-28

This release has one fix. It contains PPDS CLI 2.1.2, which has the same one: see [the changelog of the CLI](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/CHANGELOG.md).

### Fixed

- Plugin Registration: the step form accepts filtering columns for `Create`, `CreateMultiple` and `OnExternalUpdated` steps too. The field was locked for them, even if the step had a filter. (#2687)

## [2.1.1] - 2026-12-27

Nothing in the extension itself changed. It contains PPDS CLI 2.1.1, whose messages hide more kinds of secrets. [The changelog of the CLI](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/CHANGELOG.md) has its other fixes.

## [2.1.0] - 2026-12-26

Plugin Traces has a new design, the first of the screens that get one (#2577). The rest of this release makes the other screens more reliable.

**Check your data if you used an earlier version.** Some of the faults fixed here could change something other than what you chose, such as another web resource or another profile. [The notice](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/website/docs/reference/releases/data-correctness-2.0.md) says which versions are affected and what to check. It also covers the PPDS CLI, which the extension contains.

### Added

- Plugin Traces: open the step of a trace in Plugin Registration, or its table in the Metadata Browser, with a link back to the traces. (#2577)
- Plugin Traces: "Whole operation" shows every trace that has the same correlation ID, and "Only this plugin" those of one plugin. The menu of a row has both, and also filters by table or message. (#2577)
- Plugin Traces: "Delete all that match the filter" deletes in Dataverse what the filter keeps, not only the loaded traces. It counts them first and asks. (#2577)

### Changed

- Plugin Traces: the list and the details stand one above the other and fit in half a window. The exception comes first, with the frames of your own code in bold and the last lines of the trace log beside it. The list has the time the plugin started, in place of the time Dataverse wrote the trace up to half a minute later. It groups traces by day, marks failures and slow ones, and shows how long each took as a bar. The keyboard is enough for everything. (#2577)
- Plugin Traces: the stage is that of the registered step, "Pre-validation" for example, and "not known" when the step is gone. Before, the column had the kind of plugin in it. (#2577)
- Plugin Traces: the search box searches the whole environment, not only the loaded traces. (#2577)
- Plugin Traces: the filter panel is replaced by a search box, buttons for exceptions, slow traces and the time, and the menu of a row. The filters for traces without an exception and for synchronous or asynchronous ones, conditions with other operators, and the preview of the query are gone. `ppds plugin-traces list` still filters by mode. (#2577)
- Plugin Traces: an exported CSV file has four more columns at the end: when the plugin started, the stage of the step, the depth and the correlation ID. (#2577)
- Plugin Traces says what is wrong and what to do when tracing is off, the sign-in expired or the background process stopped, and keeps the list on the page when a refresh fails. A load that takes long can be cancelled. (#2577)
- Plugin Traces says what it is deleting until that has ended, and starts no second delete in the same environment meanwhile. (#2577)
- The extension has the same version as the PPDS CLI it contains from now on, and an odd middle number such as 2.1 no longer means a pre-release. There is no pre-release channel any more: if you chose **Switch to Pre-Release Version** earlier, you get the ordinary releases. (#2541)
- If you use `ppds.daemon.allowPathFallback`, update the extension and the `ppds` on your PATH together: the daemon protocol goes to version 5 (#2577), and the extension refuses a `ppds` with another one.

### Fixed

- Plugin Traces: when Dataverse can't count the traces, the line below the list says "total unknown". Before, it took the loaded traces for all of them. (#2577)
- The Solutions panel shows every component of a solution with more than 5,000, and the names of forms, global choices and field security profiles instead of their GUIDs.
- **Web Resources: Publish no longer publishes rows that do not look selected** — every clicked row, and every file opened from its name, stayed chosen while only the row clicked last was highlighted. Every chosen row is now highlighted, the **Publish** button shows how many there are, and opening a file selects nothing.
- **A notebook file that cannot be read is no longer replaced** — a `.ppdsnb` file with merge conflict markers or a hand-editing mistake opened as a notebook with one example query, and the next save wrote that over the file. The notebook now shows an error and the file stays as it is; open it as text to repair it.
- **Environment Variables: editing a text value keeps its line breaks** — the edit form showed a text value in a one-line input, so **Save** wrote the lines back joined into one. It now uses a text area, as for JSON.
- **Profiles: a failed new profile no longer deletes the secret of another one** — when creating a profile failed, the stored secret of every other profile with the same application ID or user name was deleted, so they could not sign in any more. The secret is now stored only after the sign-in succeeded.
- The Web Resources screen stopped answering for up to half a minute while it loaded a very large list. It can now be used while the rest of the list loads, and the list keeps its place. (#2632)
- **FetchXML to SQL keeps nested filters, and says what it leaves out** — switching a query to SQL in the Data Explorer or a notebook turned "active and (Oslo or Bergen)" into three conditions joined with AND, dropped conditions after a nested filter, and put the filter of a joined table on the main one, all without a word. Nested filters and several filters are now converted as they are. For what it cannot convert, such as a filter on a joined table, a join inside a join or an operator like `last-x-days`, both show a warning. `count` becomes `TOP`, and `&amp;` in a value becomes `&`.
- **Plugins: an assembly with the name of one inside a package is listed** — the panel compared names, so it left out such an assembly together with its steps. It now leaves out only the package's own assemblies.
- **Profiles: a command acts on the profile you clicked** — two profiles of one account, such as one for Dev and one for Test, shared a row id, so **Select Profile**, **Rename**, **Delete** and the other commands on the first row acted on the second profile. Every profile now has its own id. The order you gave the rows is kept; expanded rows start collapsed once.
- **Environment Variables: editing a Yes/No variable starts from its value** — a variable stored as `yes` opened as `false`, and **Save** turned it off. The form now reads `yes`/`no` and `true`/`false` in any case and saves `yes` or `no`, as Dataverse does. When there is no value, or another one, it says so and asks you to choose.
- **Notebooks: cells keep their language while you edit** — a new Markdown cell became SQL on the first typed character, and a FetchXML cell became SQL when you pasted a record ID into it. Markdown cells are now left alone, and the whole text of a cell decides.
- **Web Resources: the list is up to date after you publish** — it kept the old Modified On and Modified By until **Refresh**. It is now read again after **Publish**, **Publish All**, a save or publish in the editor, and a daemon restart.
- **Metadata Browser: global choices that could not be read are no longer shown as "CHOICES (0)"** — the section now says that they could not be read, and why.
- **Connection References: Analyze counts references and flows** — it counted the links between them, so a reference that three flows use counted three times, and it left out flows that use no reference.
- **Configure Environment can remove the label and the color** — an empty label or **(Use type default)** left the old value in place, although the message said that the configuration was saved.
- Connection References says when the status of the connections could not be read, and why, for example because an application may not list them. Only the log had the reason. (#2633)
- The question when a web resource was changed in the environment had two **Cancel** buttons. (#2626)
- **Modified On and Created On sort by date** — in Web Resources, Environment Variables and Connection References these columns sorted by the name of the month. They now sort by date.
- **Connection References: search finds references further down the list** — in a long list the search could count a match and show an empty list, and a click on a column heading brought back references that did not match. The list now holds exactly the matches.
- **Data Explorer: Load More and export return every row** — FetchXML sorted by a choice column, or from a table to its many side, such as solutions with their components, lost rows after the first page without a word.
- **Breaking:** **Data Explorer: the export no longer ends at 50,000 rows as if that were all** — Dataverse reads at most 50,000 rows of a FetchXML query that is sorted by a column of a linked table, and every query from a table to its many side, such as solutions with their components, is one. The export of such a query wrote 50,000 rows without a word; it now fails with a message that rows may be missing, and writes nothing. To export everything, start the query from the table with the many rows (components with their solution) and sort only by that table's own columns, or narrow it with a filter. This is a data-safety fix under docs/VERSIONING.md 3.4.
- **Breaking:** the export refuses a `distinct` FetchXML query from a table to its many side that has no `order` and more than one page, and **Load More** is not offered for it, because rows could be missing. Add an `order`; none is needed where the query returns the linked table's id. This is a data-safety fix under docs/VERSIONING.md 3.4.
- **Data Explorer: sorting FetchXML results orders dates and amounts by value** — they sorted by the text shown, a click on a heading showed the filtered-out rows again, and **Load More** dropped the order. Sorting now keeps to the filter and holds for the rows that are loaded later.
- **Open in Notebook keeps the Data Explorer's environment** — the new notebook was not bound to an environment, so its queries ran on the profile's default. It is now bound to the environment of the panel.
- **A notebook opened from the query history keeps the query's environment** — the notebook button in **Query History** passed on only the query, so the notebook was not bound to an environment and ran on the profile's default one. The history lists the queries of that same environment, so the result was wrong only when the default was changed afterwards. The notebook is now bound to the environment the query ran on and stays there.

## [2.0.2] - 2026-12-24

**If you ever used an `http://` environment address with a client secret, create a new secret and delete the old one.** Every earlier version is affected; 2.0.2 uses https instead. [Read the notice](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/website/docs/reference/releases/http-addresses.md). It is also in the project's [security advisories](https://github.com/joshsmithxrm/power-platform-developer-suite/security/advisories).

### Fixed

- Saving a web resource no longer overwrites a change that someone else saves at the same moment (#2278). You get the same choice as for an earlier change: compare, overwrite, or discard your work.
- If you use `ppds.daemon.allowPathFallback`, update the extension and the `ppds` on your PATH together: the daemon protocol goes to version 4 (#2278), and the extension refuses a `ppds` with another one. Otherwise the extension uses the `ppds` it comes with, and you need to do nothing.
- Data Explorer: after **Clear**, Export says that there are no results and asks for a query, and Refresh in the "Connection restored" bar does nothing. Before, both ran the cleared query again. **Clear** while Load More is running cancels it. (#2074)

### Security

- When the sign-in for a new profile fails, the message says so without internal details. If the browser reported the failure, it has Microsoft's error number, if there is one, and the page in the browser gives the reason.
- The suggested file name for a downloaded plug-in assembly or package never contains a path.
- An environment address that starts with `http://` is used as `https://`, because the access token goes with every request. If you type such an address, a message says so. Loopback addresses such as `http://localhost` stay as they are.

## [2.0.1] - 2026-12-24

Only texts and links changed. The extension works as in 2.0.0.

### Changed

- The Marketplace page no longer recommends PPDS Skills, which are for PPDS 1.x. It links to the page about using PPDS with an AI agent. (#2584)
- Links to the documentation go to its new address, https://joshsmithxrm.github.io/power-platform-developer-suite/. The old one forwards there. (#2591)

## [2.0.0] - 2026-12-24

Versions 1.9.0, 1.9.1 and 1.9.2 were the pre-releases of 2.0.0. Each has the changes made up to it, and they are only on the Marketplace's pre-release channel. Version 1.8.0 was prepared but never released.

### Added

- A package for Windows on ARM (#2583). Until now the Marketplace had none, and VS Code there installed version 0.3.4.
- Notebook environment toolbar action and **Use session default**, with in-memory acknowledgement before runs on Production or Unknown targets.

### Removed

- Three blank placeholder images that no page showed.
- Parts of the filter in the Plugin Traces panel that had no effect or a wrong one: **Recursive Calls**, the field **Stage**, **OR**, `Is Null`, `Is Not Null`, and the operators that the list cannot apply (#2519). Names have `Contains`, **Created On** has `Greater Than or Equal` and `Less Than`, **Duration** has `Greater Than or Equal`, and **Status** and **Mode** have `Equals` and `Not Equals`. For nested calls, use `ppds plugin-traces list --recursive`.
- The Plugins panel's forms for custom APIs and data providers, which could not register or change anything (#2045). The panel still shows them, and unregisters custom APIs. Register and change them with `ppds custom-apis`, `ppds data-sources` and `ppds data-providers`.
- **Breaking: SQL in the Data Explorer and notebooks is one read-only SELECT, which Dataverse runs itself** (#2301). Results are Dataverse's own. Statements that write, scripts and statements over two environments are refused before anything is sent, so the dialog that asked before a statement wrote is gone too, and Dataverse refuses `WITH` queries. Also gone: the TDS Read Replica toggle (SQL always runs this way), Explain Query, FetchXML preview, converting SQL to FetchXML (FetchXML to SQL still works), and Load More for SQL. To read further, raise the row limit or use `ORDER BY` with `OFFSET` and `FETCH`.

### Changed

- Metadata Browser: a table shows its schema name, primary ID and name columns, entity set name, ownership and object type code first. Relationships show all six cascade rules, and a lookup column shows the tables it points to. Yes and No replace a check mark and a dash, and required levels are in plain words. **Bulk API Support** is gone: it said yes for every table, because Dataverse does not tell PPDS.
- Plugin Traces: times have seconds, and the class name comes before its namespace.
- Updated the PPDS activity bar icon and Marketplace listing with the Duplex identity. The listing links to public setup guides and includes a first notebook query. Release packages resolve listing artwork from their tagged source revision.
- The default environment confirmation now lists the CLI and MCP server as consumers of the saved default.
- **Breaking: a joined table's column in the Data Explorer and notebooks is headed `alias.column` and shows its own value** (#2456). For FetchXML, the grid, sorting, the filter, copies and exports showed the main table's value when both tables have a column of that name, and nothing otherwise.
- Notebooks call a profile without a usable name by its number, as the panels do. Spaces in the optional name field of **Create Profile** mean no name (#2062).

- Extension setup leaves Git hook settings alone. The repository pre-commit helper has been removed. Run `npm run ext:lint` to check command metadata and run ESLint. See the “Older installations” section of `CONTRIBUTING.md` if a previous install configured hooks.
- **Breaking: an environment with no saved type is protected like Production**, unless Dataverse reports a sandbox, developer or trial environment (#1829, #1722). Every environment that the extension lists or adds has no saved type until you choose one, and those were treated as Development before. The panels ask before they write there, as described below. To stop the questions for a development environment, choose its type once in **PPDS: Configure Environment** and confirm **Lower protection**.
- **Configure Environment asks before lowering write protection.** A type change that weakens an environment's protection (for example Production to Development) shows a modal that says what changes; only **Lower protection** saves it, and dismissing the modal saves nothing. Breaking for other clients of the daemon: `env/config/set` now refuses such a change unless `confirmLowerProtection` names the environment. The daemon checks only that `confirmLowerProtection` equals the environment URL; it cannot tell whether a person saw a prompt, so any client of the daemon can send it (as the CLI README says, the acknowledgement is not an authentication boundary). `env/config/get` reads `environments.json` each time, so it shows a type another process saved while the extension was open (#1829).
- **The panels ask before they write to a protected environment** (#1722, #1728). That is one saved as Production, or one without a saved type unless Dataverse reports a sandbox, developer or trial environment. The question names the environment, its type, the profile and the change. Binding or clearing a connection, changing a variable, creating a table or column, setting the trace level and saving a web resource ask once for each environment and profile in a window, and again when the type changes. Publishing the selected web resources asks every time. If you say no, nothing is written. A type that you choose with **PPDS: Configure Environment** always wins: choose Production to be asked for a sandbox too, or Development to stop the questions. Removing an environment whose saved type protects it asks first (**Lower protection**).
- The questions before deleting tables, columns and traces, before **Publish All** and before trace level **All**, and those of the Plugins panel, name the environment, its type and the profile. The type in the panel can be another one, because it may come from discovery or from the address. The write goes there even if the panel has moved to another environment meanwhile, and the result then names the environment (#1728). **Saved** after a web resource save names it too, because its **Publish** button publishes there.
- When the daemon ends or is restarted before it answers a write, every panel says that the change may have been made, so that you check before you try again. It read as a plain failure (#1728).
- Environment Variables says when a value was not saved because the variable no longer exists. It closed the form as if it had worked. A failed save now shows in the form, keeps what you typed and leaves the list in place (#1728).
- **Sync deployment settings** in Environment Variables and Connection References never sends a solution of the environment you just left, and a sync started before a switch finishes for the environment it was started on and names it in the result. A failed sync no longer replaces the list in Environment Variables. In Environment Variables the button no longer stays on “Syncing...” when no solution is chosen or the file dialog is closed.
- **Breaking (behaviour): a click on an environment in the Profiles tree no longer changes the default environment.** A single click on an environment that was not the default used to make it the active profile's default at once, with no prompt, and the PPDS CLI, TUI and MCP server then targeted it for every command that names no environment. A click now only selects the row. To change the default, right-click the environment and choose **Set as Default**, or use **Set Default Environment by URL...** (formerly **Enter URL manually...**); either shows a modal naming the active profile, its current default and the new one, and only **Change Default** changes it. Both change the active profile's default, also when used on a row under a profile that is not the active one (#1726).
- **Breaking: the `ppds.openNotebooks` command is removed.** It did the same as `ppds.newNotebook` (**PPDS: New Notebook**); the Tools view's notebook entry, now labelled **New Notebook**, runs that command. A keybinding to `ppds.openNotebooks` must be changed to `ppds.newNotebook`. The Command Palette no longer lists commands that act only on a right-clicked Profiles-tree or Plugin Registration node (the nine environment-node **Open ...** commands, **Set as Default**, **Test Connection**, **Copy URL**, **Remove Environment**, **Select Profile**, **Rename**/**Delete Profile**, **Invalidate Tokens**, **Move Up**/**Move Down** and the four plugin tree actions), so no two palette entries share a title and none of them silently does nothing; **Set Default Environment by URL...** is now listed (#1730).
- Bundle the self-contained .NET 10.0.16 CLI on all five VSIX targets. No separate runtime install is needed; native OS dependencies still apply. Candidate validation executes the actual archived CLI on matching native hosts without contacting Dataverse or publishing a package.

- The extension contains the CLI of the same PPDS release, including bounded flow activation, form-write safeguards and plugin/web-resource reliability fixes. Update the Extension and bundled daemon together; missing or mismatched captured identity fails closed with recovery guidance.
- **Breaking: the extension no longer starts a `ppds` from PATH unless you allow it, and refuses a daemon on another protocol version.** Before, when the bundled daemon was missing or not executable (and there was no development build), the extension silently started whatever `ppds` came first on PATH, of any version. Now it starts one from PATH only when the new setting `ppds.daemon.allowPathFallback` is on (in user settings only: a workspace's settings cannot turn it on), and otherwise shows an error naming the setting. At start-up the extension calls the daemon's new `daemon/hello` method with its protocol version and sends no other request until the daemon has answered; it refuses the whole connection, with one notification saying whether to update the daemon or the extension, when the daemon reports a lower, higher or no protocol version; this includes every daemon released before this version. A refusal is remembered: later commands fail with the same message without starting that daemon again, until the binary or the setting changes or you run **PPDS: Restart Daemon**. The log names the binary started (bundled, debug build or PATH, with its full path) and the daemon's version. What breaks: running the extension against a globally installed `ppds` (for example a .NET tool) needs `"ppds.daemon.allowPathFallback": true`, and that `ppds` must be the version that matches the extension. Marketplace installs, which bundle the matching daemon, are unaffected (#1729).
- Updated vscode-jsonrpc from 9.0.2 to 10.0.0 (#1510).
- Panels accept messages only from VS Code.
- Refreshed development/packaging tooling: `@vscode/vsce` 3.9.2 to 4.1.0, `@vscode/test-electron` 3.0.0 to 3.1.0, ESLint 10.5.0 to 10.14.0, typescript-eslint 8.70.0 to 8.72.2 and Stylelint 17.14.0 to 17.16.0 (#1494, #1455, #1451, #1454, #1496, #1583, #1585).
- Updated `minimatch` from 11.0.9 to 11.0.21 in the TypeScript lint tools. The installed extension does not contain it (#2304).
- Repository development/packaging tooling now uses Node 26. The VS Code requirement remains `^1.116.0`; Extension execution is separately qualified in its Node 22 host. Tooling Node versions do not redefine the Extension host runtime (#1445).

### Fixed

- Metadata Browser: **Refresh** with a table or choice open loads it again and keeps its tab. Before, the right side stayed at "Loading entities...".
- Connection References: after **Analyze** and then **Refresh**, a late analysis no longer replaces the list, nor the other way round. An analysis or refresh that fails shows the error in place of "Loading...".
- Plugin Traces: every tab of an open trace is in view at half the width of a screen.
- Panels at half the width of a screen: toolbars take more lines instead of squeezing or cutting off their buttons, lists scroll sideways instead of overlapping their headings, and the Metadata Browser keeps all its tabs and its status line in view.
- A slow answer no longer lands in the wrong place: a search in one tab of the Metadata Browser in the tab opened after it, a table in the place of a choice selected after it, or a plug-in timeline in the next trace. Opening several connection references quickly shows the details of each.
- **The toolbar buttons of every panel look like buttons**, and Tab reaches them. Published versions showed them as plain text that only a mouse could use, because the package left out the library that draws them. The package now has that file and its license texts.
- **When a sign-in opens a browser window, a notification says so and has Cancel.** The window can be behind VS Code or on another screen. PPDS waits up to 5 minutes. Before, Create Profile showed only "Creating authentication profile..." and waited without an end, and a panel or list that had to sign in again said nothing. Creating a profile with a device code can be cancelled too.
- After a restart of the daemon, the notification with a device code appears again.
- Metadata Browser: **Max Length** shows a dash for a column without a length, not "undefined".
- Plugin Traces: a trace without a duration has an empty **Duration** in the exported CSV, not "undefinedms".
- Notebooks: a refused or failed cell shows only the message, without PPDS's own stack trace under it.
- Plugin Traces: the count says how many traces there are and how many are shown, such as "newest 100 of 1,374", and **Load more** gets the next ones, up to the 5,000 that Dataverse returns at once. It says "filtered" only with a filter. The line **Stage** is gone from a trace: Dataverse does not record the stage, and the panel showed the operation type there.
- Import Jobs: the list no longer says "Succeeded" or "Failed" on the progress alone. It says **Completed**, or **Ended early** below 100 percent. Open a job, and its row shows the import's own result: **Succeeded**, **Failed** or **Unknown**, with the reason as a tooltip.
- Import Jobs: progress is a whole number, and a job without an operation context shows a dash, not "None".
- Connection References: **Shared** is left out when PPDS does not know whether a connection is shared. It said "No".
- Plugins: **Hide Microsoft** also hides Microsoft's custom APIs, data providers, data sources and service endpoints, and the counts say so.
- Profiles: **Select Profile** is offered only for a profile that is not active, and **Profile Details** shows the profile that you clicked, not the active one. Token status and tenant are shown for the active profile only.
- The message for a sign-in with a device code says that the code is in a notification, not in the terminal.
- The four **PPDS Debug** commands show in the Command Palette only while the extension is being developed.
- Signing in with a user account on macOS no longer stops with `Value cannot be null. (Parameter 'keyChainServiceName')` (#2567). Tested automatically on macOS without an account; a complete sign-in was not tried.
- Web Resources panel: when a web resource cannot be opened, a message says why, and offers to sign in again if the session has expired. Before, the click did nothing (#2097).
- Web Resources panel: a web resource that is not stored as UTF-8, such as a script in an old Windows encoding, is not opened, and a message says why. Before, its special characters were replaced without a message, and a save stored the damage (#2534).
- **The profile you choose is the one that is used.** If another PPDS window or command deleted a profile while the extension still showed it, its number or name could belong to another account, and Delete, Rename, Select, Set Default Environment or an open panel then acted on that account's profile. The extension now says exactly which profile it means, and shows a message to refresh the list if that profile is gone. After you create a profile, the environment you pick is saved in that profile (#2156).
- **A panel acts only when it knows its profile and environment.** If a panel could not read the profile list, or the active profile has no environment, its requests used whichever profile was active by then, also for Set Trace Level, Delete, Save and Publish All. The panel now reads the list again, does nothing with that click and says why (#2156, #2075).
- Export in the query panel runs as the profile whose rows it shows, also in a panel opened from a notebook (#2075).
- The third-party notices now list `dompurify` and `marked`, which the extension already included.
- Data Explorer: a `TOP` or `DISTINCT` you typed is no longer removed before the query is sent. It used to be dropped whenever Top N and DISTINCT were not switched on in the menu, so the query returned other rows than asked for. Top N now replaces only the number, and keeps a typed `DISTINCT`. Where the panel cannot be sure that Top N or DISTINCT covers the whole result, as in a `UNION`, it does not run the query and says why (#2301).
- Exporting a query says when the 100,000-row limit left rows out, and exporting a notebook cell says when the query has more rows than the cell returned.
- Data Explorer: **Top N** in the menu asks for the number of rows. Choosing it did nothing, because VS Code blocks the kind of prompt it used. The status line and the export message name the Top N that a query was sent with (#2301).
- Data Explorer: a FetchXML query that sets no limit loads 100 rows (`ppds.queryDefaultTop`), says when there are more, and offers **Load More**. It showed the first 100 rows as if they were all. A FetchXML query with its own `count` runs; it failed, because PPDS added a `top` to it. One with its own `page` or `paging-cookie` is refused, because **Load More** and export count the pages themselves.
- Data Explorer: **Load More** works for `distinct` and grouped FetchXML that has an `order`. Without one, pages repeat rows and miss others, so the status line says "more available; add an order to the query to load more". **Load More** also keeps the loaded rows when it reaches the panel's limit of 5,000.
- **PPDS: Test Connection** uses a FetchXML query, so it also works where the SQL endpoint is switched off.
- Data Explorer and the shared environment picker now distinguish unnamed profiles, numeric names and names like "Profile 2". Late startup responses no longer replace your selection (#1659).
- The Connection References and Environment Variables panels list what the chosen solution contains. Before, choosing a solution always gave an empty list, and Connection References opened empty. **Sync Deployment Settings** removed every entry from an existing file and reported success; it now keeps the values of everything still in the solution, including typed entries for secret variables, and refuses a file that has nothing in common with the solution instead of emptying it. If you synced a file from either panel, check it against source control. After an environment change, both panels offer that environment's solutions (#2295).
- In the Plugin Traces panel, the Exceptions and Success filters show only those traces. Exceptions showed every trace and Success none (#2364).
- In the Plugin Traces panel, **Async Only**, **Sync Only** and a condition on Mode show only those traces. They showed every trace (#1947).
- **Delete selected** in the Plugin Traces panel deletes the trace that is highlighted. After you chose another trace in the timeline, the list highlighted that one, but the trace you had clicked before was deleted. The question names the plug-in, the message, the table and the time of the trace; it said only "Delete 1 trace(s)?". While the list loads or shows an error, nothing is selected, and **Export** has no rows. When something else fails, such as reading the trace level, the list stays and the error is shown above it (#2519).
- Every condition in the filter of the Plugin Traces panel does what it says (#2519). The operator was ignored except for Status, so **Created On** `Less Than` a time listed the traces after it, and **Mode** `Not Equals` `Sync` listed the synchronous ones. All conditions apply together. Two that contradict each other, such as two plugin names, give a message; before, one of them was dropped. A changed or removed condition applies by itself; before, you had to press Enter in its value. **Last Hour** and **Last 24 Hours** move along when the list refreshes.
- The Solutions panel loads again. The daemon refused every request it sent, with "Unable to find method 'solutions/list/4'" (#2284).
- The tooltip of a table cell such as `R&D` is now `R&D`, not `R&amp;D`.
- On Windows, the extension asks for no console window when it starts its bundled `ppds`, so none can appear.
- Plugin traces "delete older than N days" deletes only traces created strictly before now (UTC) less N days, compared on the full date and time; before, the daemon compared with `on-or-before`, which Microsoft documents as comparing with a date, so it could also delete traces from later the same day. N must be from 1 to 36500; the daemon refuses anything else with `Validation.InvalidValue` before connecting (#1920).
- The Plugins panel can register and edit webhooks and Service Bus endpoints. Each edit checks the environment and profile and reloads the saved record (#1860).
- Plugins panel: steps and images can be edited, from the detail pane's **Update** button or a node's right-click menu. A form sends only what was changed (#2044).
- **Breaking:** Plugins panel: registering a step or image never changes an existing one; before, it replaced the one with that name. If the name is taken, the form says so and keeps what you typed. Use **Update** to change it. To give a step on a webhook or a Service Bus endpoint a new secure configuration, unregister it and register it again (#2267).
- Plugins panel: images show under their steps (#2274). The Message and Entity views group steps by their own message and table, and include the steps on webhooks and service endpoints (#2275). A custom API opens to its request parameters and response properties (#2276).
- Plugins panel: **Register Assembly** uploads a .dll that is not registered yet, with every plug-in class in it. Either all of it is registered, or nothing. An assembly name that is taken is refused. A class whose base class is in an assembly outside the file is left out, and the panel names it.
- Plugins panel: **Register Package** registers a .nupkg that is not registered yet, in the unmanaged solution you choose. The question shows the package's name before anything is uploaded, because it starts with the prefix of the solution's publisher and cannot be changed later. A package that is already registered is refused, never updated; when it is registered under another publisher, the question says so. The panel says when a package has no plug-in types. When **Register Assembly** is refused for an assembly that is not signed, the message says that such an assembly needs a package (#2142).
- Plugins panel: the Register Step form suggests messages and tables while you type, and the step and image forms list a table's columns to tick under **Choose Columns**.
- Plugins panel: the form for a new step starts with **Can be bypassed** off, as Dataverse does, and registers the step with it on when you tick it (#2483). In 1.6.3 it started ticked.
- Plugins panel: **Unregister** on a package removes it with its assemblies and their plug-in types; before, it always refused, because a package holds an assembly. It still refuses while steps are registered on them. When a custom API is in the way of a package, an assembly or a plug-in type, the message names it. When something else uses one of them, such as a data provider, nothing is deleted and the message says so, with the data provider's name. A package's detail says that its version is the one it was first registered with, which Dataverse never changes.
- Plugins panel: every form goes only to the environment and profile it was opened for. If the panel has moved to another since, nothing is sent (#2164).
- Plugins panel: a form stays open, with what you typed, until the service accepts it, and shows the service's reason when it does not. It also survives a switch to another editor tab. Other failed actions show a message above the tree instead of replacing the tree (#2046). The toolbar wraps in a narrow panel.
- Plugin Registration: **Enable Step**, **Disable Step**, **Unregister** and **Download Binary** on a tree node's right-click menu now act; before, each only showed "Use the plugin tree to ...". They act in the panel the node belongs to, with that panel's profile and environment, even when another Plugin Registration panel is active; if that panel has been closed, nothing is sent. Enable, Disable and Unregister first show a modal naming the node, the environment and the profile, and the request goes to the environment shown there. Unregister is offered on packages, assemblies, types, steps, images, service endpoints and custom APIs (not data sources or providers, or the message and entity groups), and never forces a cascade: a package or an assembly whose plug-in types have steps, a type with steps, a step with images, a service endpoint with steps and a custom API with parameters are refused, and the panel says what to remove first. A node that no longer exists, or an assembly that belongs to a package, is refused with the panel's own wording too, and no unregister refusal shown in the panel carries a record id. Unregistering an assembly also removes its plug-in types, and its modal says so. **Update Assembly Binary** and **Update Package Binary** first show a modal naming the file, the record, the environment and the profile. Registering a step or an image from the panel's forms also asks first, naming the environment and profile. Typing a URL in a panel's environment picker no longer sends `env/config/set` a `profileName` parameter the daemon does not declare (#1730).
- Plugins panel "Update Assembly Binary" and "Update Package Binary" now work: they send the selected assembly's or package's id, and the daemon replaces that record's content. Before, the request carried no name, which the daemon requires, so every upload failed before reaching Dataverse. The update goes to the selected record even when another assembly has the same name; a file of a different assembly (or a package with another .nuspec ID) is refused, as is a managed assembly or one that belongs to a package. It goes only to the environment and profile the tree was read from: if the panel has moved to another since, the upload is refused (#2142, #2164).
- Bound notebook runs independently to the selected environment and captured authentication identity during concurrent SQL/FetchXML runs, cancellation, queued execution, completion and conversion. Profile rename/reorder cannot redirect captured queries.
- When the most panels of a kind are open, opening another never shows a panel of a different environment or profile. The open panel on the requested environment and profile comes forward, or a message asks you to close one. Before, the oldest panel came forward without a word, so you could read or change the wrong environment. This applies to every panel, and to a notebook query opened in Data Explorer (#2034).
- Attributed outputs, errors, record links, exports and query history to the executed environment; preserved valid legacy notebooks with missing or partial environment metadata.
- Cancel, Escape or a notebook interrupt now shows "Cancelling… waiting for the daemon" at once, and the Data Explorer's Cancel button shows it was used; before, nothing changed on screen until the daemon answered the cancelled request (#2002).
- **PPDS: Restart Daemon** run while the daemon is still starting now drops that start-up and ends with a fresh daemon that has passed the protocol check (or with its refusal); before, it failed with "Daemon exited during startup with code null". A remembered protocol refusal now also ends when only the `ppds.dll` beside the `ppds` executable changes, as after a debug rebuild; before, it lasted until **PPDS: Restart Daemon** or a window reload. This includes a `ppds` found through a relative PATH entry. Changes to another `ppds` that the extension would not start do not end it. Commands waiting for the dropped start-up get the result of the fresh one, also when it comes after the 15 seconds a command otherwise waits for the daemon to start, and a daemon that fails to start at activation or on **PPDS: Restart Daemon** is reported in one notification instead of two. A process error reported after the daemon has started is still shown, once for each daemon process. Late errors, exits and heartbeat answers of a daemon that was replaced no longer affect the fresh one, and closing the extension while the daemon is starting stops it at once without an error. When the daemon crashes, a command waiting for its answer now gets the answer if the daemon had already written it and otherwise fails, where before it could wait forever. It is not sent again, and because the daemon may have done the work before it crashed, check the result before you repeat a write. A command that follows such an answer goes to a fresh daemon, also when the old one closed its output without exiting. With a debug build on Windows, the files that the old process still locks no longer keep the fresh daemon from starting. The log now gives the full path of a `ppds` found through a relative PATH entry instead of saying that none was found (#2099).
- Data Explorer: a slow answer to an earlier execution, or to Load More, no longer replaces the result of a newer execution, and an answer that arrives after the panel's environment or profile was switched is no longer shown under the new one, re-run after re-authentication; the panel says it was not shown. Refresh and Load More keep using the current execution (#1662).
- Data Explorer: switching the panel's environment or profile now clears the previous result, so Load More no longer sends the previous query and paging cookie to the new target and appends that page under the previous rows, and Export no longer re-runs the previous query on the new target; it asks you to run a query first. The export picker title and its completion message name the environment the result came from. Cancel or Escape during Load More now cancels the page request, shows "Cancelling…", keeps the rows already loaded and offers Load More again (#2025).
- Data Explorer and the other panels with an environment picker: when two environments are picked in quick succession and the first one's settings arrive last, the toolbar and panel title now show the second environment with its own type and colour; before, the toolbar could name the first environment. The same holds when one environment is picked twice: the later pick's settings stay. A manually entered URL whose save finishes after another environment was chosen no longer replaces that later choice or clears its results (#2076).
- Data Explorer and the other panels with an environment picker name the environment you pick at once, in the toolbar and the title. Before, they named the previous one, with its rows, colour and type, until `ppds` had answered, while a query or a change already went to the new one (#2123). A web resource opened in that moment could also make files still open from the previous environment save to the new one; now it is not opened until the new environment is known.
- A panel forgets the previous environment when you pick another one (#2123). Before, its page kept the rows, the selection and the open details, so **Publish** in Web Resources and **Delete selected** in Plugin Traces could act on the new environment with what was selected in the previous one, and typing in a search box could bring the old rows back. A connection bind that finishes after the switch now names its environment in a notification instead of changing the rows of the new one, and answering the question about trace level **All** after a switch changes nothing.
- An environment you pick while a panel is still opening is no longer replaced by the profile or environment the panel was opening with (#2122).
- "Re-authenticate" after a session-expired error in a panel (Data Explorer, Solutions, Import Jobs, Environment Variables, Connection References, Plugins, Plugin Traces, Metadata Browser, Web Resources) now discards the daemon's cached connection for the profile that panel uses before retrying; before, it discarded the active profile's connection instead, so a panel on another profile kept failing and the active profile's connection was rebuilt for nothing (#1725).
- Opening a panel from an environment in the Profiles tree (the "Open … for environment" commands and Test Connection) now uses the profile that environment is listed under; before, it used the active profile, so a panel opened under another profile read and wrote with the active profile's identity while its title named the clicked environment. Web resource documents are read, saved and published with the profile of the panel they were opened from, including when two Web Resources panels are open on the same environment under different profiles (each opens its own document), and "Environment Details" on another profile's environment no longer shows the active profile's user and identity (#1727). A panel's environment id (Maker links and the Web Resources documents it opens) now comes from the panel's own environment; before, a panel opened for one environment took the active profile's saved environment id, so a web resource opened from it could be saved into that other environment. A panel has no id rather than guess when two environments share its URL with different ids (#1826).
- Panels (Solutions, Import Jobs, Environment Variables, Connection References, Plugins, Plugin Traces, Metadata Browser, Web Resources) now discard a slow response that arrives after the environment was switched or after a newer request for the same data started. This covers lists, details, pickers and the Plugin Traces timeline and trace level, so the previous environment's items no longer repopulate the list and later edit, bind or toggle actions no longer start from the previous environment's data. Writes (toggle, update, bind, save and so on) and their success or error messages are not affected, and a write that completes after a switch no longer refreshes the old environment's node in the new environment's tree. Responses are dropped rather than cancelled; Data Explorer is unchanged (#1731).
- The Connection References connection picker lists the connections of the panel's own environment, not those of the profile's selected environment, and binding checks that the chosen connection belongs to that environment. When the daemon cannot list them, the picker shows why instead of loading for ever (#1827).
- Web resource editor: saving no longer overwrites changes you have not seen, and a failed save no longer looks like a successful one.
  - **Opening and reading.** A web resource that no longer exists is reported as not found, and one whose content the server does not return is reported as unavailable. Before, both opened as an empty file, and saving it wrote the empty text back. An empty web resource still opens as empty, and one that was never published opens its draft directly.
  - **Conflict checks.** A save is refused, with your changes left in the editor, if PPDS has no server copy of the file to check against, or if the server does not report when the file last changed. Before, the save went through without a conflict check. Opening a web resource again while an editor still shows older text no longer hides a change made by someone else. A slow read that finishes after a save no longer undoes that save's conflict check. A view shows the published version only when you choose it, never in place of the editable draft.
  - **Discard My Work, Use Server Version and Cancel.** **Discard My Work** and **Use Server Version** first fetch the server's current draft. If that fails, nothing is discarded: the save fails, your changes stay in the editor, and later saves are still checked against the copy you had. Otherwise PPDS replaces the text of that file's open document (never whichever editor has focus) with the server version, but only if the document is still open, unchanged since you saved and holding the text being saved, and the server version uses the document's line endings. If any of that does not hold, or the editor does not end up holding exactly the server version, the server version is not adopted and the save fails with a message saying so; Undo restores your text if the editor changed. When the server version is loaded, the save is still reported as failed because your text was not saved: nothing is uploaded and the file stays marked as modified. Saving it again without further changes writes nothing to the server and marks it saved; Undo brings your changes back. Cancel or closing the conflict dialog fails the save; before, VS Code marked the file as saved.
  - **File: Revert File.** Reverting a file with unsaved changes loads the server version as the copy later saves are checked against, once the editor shows exactly the content PPDS read and no save has started since.
  - **Saves that cannot be confirmed.** When the server accepts a save but PPDS cannot confirm the result, the notification says "verification pending". Before your next save of that file, PPDS checks the server's content. If the server holds what you saved, unchanged text is not written again. If the content differs, you are asked before it is overwritten.
  - **Publishing.** The **Publish** prompt no longer holds up the save, and a publish failure is shown as its own error instead of failing a save that succeeded.
  - **Environments.** Conflict checks, retries, verification, discard, revert and publish use the URL and profile of the panel that opened the document. A restored tab whose environment and profile have no registered panel refuses server operations until you reopen it from the corresponding Web Resources panel.
  - **Known limit.** A change someone else makes between the conflict check and the save can still be overwritten.

### Security

- Bundle DOMPurify 3.5.1 (was 3.4.17), the HTML sanitizer the extension ships for the Monaco editor, to address [GHSA-qm7q-q8h9-jg8q](https://github.com/advisories/GHSA-qm7q-q8h9-jg8q) and [GHSA-hrxw-jjj6-2g2j](https://github.com/advisories/GHSA-hrxw-jjj6-2g2j). Both need the `SAFE_FOR_TEMPLATES` option, which neither the extension nor Monaco uses, so the extension was not exposed. Monaco stays at 0.55.1 (#2148).

## [1.6.3] - 2026-12-22

### Fixed

- **The Solutions panel loads again.** In 1.6.0 to 1.6.2 it stopped with "Unable to find method 'solutions/list/4'" (#2284).
- **Sync Deployment Settings no longer empties the settings file.** The Connection References and Environment Variables panels now find the chosen solution. A sync is refused, and the file is left as it was, when none of its entries are in that solution, and an entry you typed for a secret variable is kept (#2295).
- **A sync keeps a value typed under a name in another letter case**, and is refused when the file lists a name twice (#2295).
- A new Environment Variables panel starts without a solution, as its picker shows, and Sync Deployment Settings asks for one. It used the last chosen solution without showing it (#2295).
- The Connection References and Environment Variables lists show what the chosen solution holds. They were empty before (#2295).

### Changed

- Bundle CLI 1.4.3.

### Known issues

- SQL statements can still read or change the wrong rows, as in every 1.x version. Do not run SQL INSERT, UPDATE, DELETE or MERGE with this version (#1678).

## [1.6.2] - 2026-10-30

### Security

- Bundle DOMPurify 3.4.17 for notebook HTML sanitization and consume the patched cryptography and MessagePack dependencies in CLI 1.4.2.
- **Extension packaging tooling** — updated the development-only authentication dependencies used by `@vscode/vsce` to address [GHSA-xcx6-jx8p-x3h5](https://github.com/advisories/GHSA-xcx6-jx8p-x3h5). Extension development and packaging now require Node.js 22+; Extension runtime authentication is unchanged ([#1484](https://github.com/joshsmithxrm/power-platform-developer-suite/pull/1484)).

### Changed

- Bundle CLI 1.4.2, including corrected metadata draft verification, plugin package validation, reference-cache recovery/account isolation, and Timeline form validation. Commands available through the bundled CLI retain their existing surfaces.
- Update vscode-jsonrpc to 9.0.2 and refresh build/test dependencies. The stable channel, VS Code `^1.116.0` requirement, and Node 22 typing alignment are retained.

## [1.6.1] - 2026-09-12

### Fixed
- **Extension release packaging could silently bundle a mis-versioned CLI** — the publish workflow now fetches full git history and tags, resolves the co-located `Cli-v*` release tag, and verifies the CLI assembly's MinVer version matches that release before packaging the VSIX ([#1407](https://github.com/joshsmithxrm/power-platform-developer-suite/pull/1407)).

### Changed

- **Bundled CLI updated to 1.4.1** — carries corrected NuGet plug-in package deploy/unregister behavior, side-effect-free DML dry-run planning, and the patched runtime dependency graph from the coordinated patch train ([#1399](https://github.com/joshsmithxrm/power-platform-developer-suite/pull/1399), [#1400](https://github.com/joshsmithxrm/power-platform-developer-suite/pull/1400), [#1401](https://github.com/joshsmithxrm/power-platform-developer-suite/pull/1401), [#1402](https://github.com/joshsmithxrm/power-platform-developer-suite/pull/1402)).

## [1.6.0] - 2026-07-15

Stable-channel release (even minor per odd/even convention; 1.5.x is the pre-release channel).

### Fixed
- **Metadata Browser and 4 other panels rendered only the first ~22 rows, then an empty void** — the shared `DataTable` virtual scroll sized its window from an inner wrapper that was never height-bounded, so it never scrolled and only the initial buffer rendered. The wrapper is now a bounded flex-column host, so long lists (attributes, import jobs, environment variables, connection references, web resources) render and scroll fully (#1365, #1366).
- **Metadata Browser Choices tab** — expanding a choice row no longer collapses the table columns into unreadable slivers (an over-wide colspan under `table-layout:fixed`), and every entity choice / global option set now renders instead of stopping after ~21 rows (tables were populated while detached from the DOM) (#1367).
- **Single-row tables rendered empty** in every DataTable panel due to an initial visible-range sentinel colliding with a real single-row range (#1367).

### Added
- **Full attribute metadata in the properties panel** — clicking an attribute now shows the complete, grouped property set (General / Flags / Behavior / Security / Type Details / System) instead of a curated dozen; booleans display for both true and false. Backed by a widened daemon attribute contract (bundled CLI 1.4.0) (#1369).
- **Auxiliary attributes are identified and managed** — lookup name/yomi companion attributes (which carry `AttributeOf`) are hidden by default with a disclosed **"Hide auxiliary (N)"** toggle that restores them in one click; when shown they are visually marked and labelled `aux of <parent>` instead of appearing as broken blank-name fields (#1368).

### Changed
- **Metadata Browser tab order** — Configuration now precedes Attributes and is the landing tab when selecting an entity (entity-level detail before the attribute drill-down) (#1370).
- **Bundled CLI updated to 1.4.0** — carries the full-fidelity attribute metadata contract and the `attributeOf` marker that power the properties panel and auxiliary handling above (#1369).

## [1.4.1] - 2026-07-14

### Changed
- **Bundled CLI updated to 1.3.0** — brings plugin-step functional-identity matching for deploy/diff/clean, a clear error instead of a silent global step when a configured entity has no SDK message filter (surfaced through the plugin panel's register/deploy flows), and working `plugins extract` from the extension's bundled single-file CLI (#1294, #1295, #1332).

## [1.4.0] - 2026-06-17

### Added
- **Connection picker for connection-reference binding** — the Connection References panel detail card gains a Change/Bind button (disabled for managed CRs) that opens a modal picker filtered by connector id and supports unbind via the empty option. Backed by new `connectionReferences/bind` and `connections/list` daemon RPC endpoints and `IConnectionReferenceService.BindAsync`, which writes `connectionid` on the Dataverse `connectionreference` entity (#592, #1058).

### Fixed
- **Plugin Traces "Status" Advanced filter is now honored** — the conditions switch had no `Status` case, so `Status = Exception`/`Success` silently fell through and the daemon returned all rows regardless of the selection; it now maps Equals/Not Equals against `Exception`/`Success` to the `hasException` filter. Also guards against an invalid `Created On` date (#1006, #1040).
- **Command palette grouping** — 17 commands that previously appeared ungrouped now group under the **PPDS** category in the command palette, matching the other commands (#1263).

## [1.2.0] - 2026-04-26

Stable-channel release (even minor per odd/even convention). Post-GA polish across all panels.

### Added
- **Diagnostic markers** — Monaco squiggles for SQL and FetchXML syntax errors in notebooks (#650, #966).
- **Metadata Browser** entity configuration tab and global optionset details (#924).
- **Per-panel profile and environment scoping** — each panel tracks its own active Dataverse context independently (#887, #888, #903, #936).

### Changed
- Standardized toolbar layout and search bar placement across all panels (#898, #899, #933).

### Fixed
- Profiles tree view no longer stuck in infinite spinner — added RPC timeouts and error states (#904, #909).
- Sync Deployment Settings no longer hangs on large environments (#893, #908).
- Import Jobs panel no longer opens two XML documents on single click (#891, #919).
- Plugin Traces toggle now shows visual feedback when changing trace settings (#895, #919).
- Environment Variables and Connection References "Active only / All" toggle clarified (#894, #919).
- Solutions panel no longer shows fabricated "All Solutions" entry; component type names auto-synced (#890, #892, #916).
- Solution filter state now syncs to webview on panel open (#902, #918).
- Plugin Registration toolbar buttons and tree collapse toggles styled correctly (#896, #897, #922).
- Plugin Registration help link updated to main docs page (#900, #921).

## [1.0.0] - 2026-04-18

> Enjoying PPDS v1.0? Please [leave a review on the Marketplace](https://marketplace.visualstudio.com/items?itemName=JoshSmithXRM.power-platform-developer-suite&ssr=false#review-details) — reviews are the single biggest conversion signal for new users.

First stable release. Per the odd/even minor convention, `1.0.0` is a stable-channel release on the VS Code Marketplace. Consolidates `0.5.0` (daemon-backed ground-up rebuild) and `0.7.0` (pre-release feature pass) into a single stable baseline.

### Added

- **Daemon-backed architecture** — Thin VS Code UI layer delegates all operations to the `ppds serve` daemon via JSON-RPC. Authentication managed by the CLI profile store.
- **Profile and environment management** — Create, delete, rename, select profiles from the sidebar. Browse and select Dataverse environments. Status-bar profile indicator with click-to-switch quick pick; shows a friendly name for unnamed profiles. Environment color theming — a 3-pixel top border on panel toolbars driven by environment type (Dev / Test / Prod) and a 4-pixel left border driven by per-environment color, with per-panel persistence.
- **Notebooks (`.ppdsnb`)** — SSMS-like query experience with SQL and FetchXML cells, IntelliSense (autocomplete for tables, columns, FetchXML elements/attributes), FetchXML syntax highlighting, query history, CSV/JSON export per cell, notebook-environment selection.
- **Data Explorer panel** — Webview for quick ad-hoc queries with virtual scrolling for large result sets.
- **Solutions panel** — Expandable component groups with managed/visible toggles and Maker Portal buttons.
- **Plugin Traces panel** — Split-pane interface with timeline waterfall, trace-level management, volume warnings, filter bar, age-based cleanup, date-range filters, and Maker Portal links.
- **Metadata Browser panel** — Split-pane entity explorer with five-tab detail (Attributes, Relationships, Keys, Privileges, Choices), global option-set aggregation, per-panel environment picker with search/filter.
- **Connection References panel** — Status badges (Connected / Error / N/A), detail pane with related flows, orphan detection.
- **Environment Variables panel** — Type-aware editing, override / missing-value indicators, persisted solution filter.
- **Web Resources panel** — Type-color badges, solution filtering, text-only toggle, publish-selected button, modified-on detection, binary-type protection.
- **Import Jobs panel** — Search bar, Operation Context column, record count with filtered-status display.
- **Plugin Registration panel** — Tree view with enable/disable/unregister step actions and binary download.
- **Shared `SolutionFilter` component** — Reused across multiple panels for consistent filter UX.
- **`ListResult<T>` and `DataTable` upgrades** — Virtual scrolling for large result sets, three-state column sorting with `sortValue` support for dates/numbers, cell selection plus `Ctrl+A` / `Ctrl+C` TSV copy via `SelectionManager`, header styling, row striping, cell tooltips, full-row search matching. All eight panels gain `findWidget` and `retainContextWhenHidden`.
- **Query hints banner** — RPC response includes `dataSources` and `appliedHints`; webview renders a cross-environment banner when multi-profile queries are detected.
- **Environment Details command** — Org and connection info for the active environment.
- **Environment-variable authentication** — Stateless CI/CD via `PPDS_CLIENT_ID`, `PPDS_CLIENT_SECRET`, `PPDS_TENANT_ID`, `PPDS_ENVIRONMENT_URL`. Takes precedence over profiles.
- **Session persistence** — Solution-filter selections restored across sessions via `globalState`.
- **UX polish across all panels** — Search bars on Import Jobs, Plugin Traces, Connection References, Environment Variables, and Web Resources; Managed/Visible toggles for Solutions; `Unknown` status labels instead of `N/A`; ISO timestamp formatting; expandable detail rows with chevron toggles; `X of Y` record count display; Maker Portal buttons on Solutions and Plugin Traces; title-case column headers.
- **FetchXML parsing performance** — Lazy regex for multi-entity queries reduces parse time on complex FetchXML.
- **"Open Documentation" command** — Opens the canonical GitHub Pages docs site.

## [0.7.0] - 2026-04-17 (pre-release)

Major feature pass restoring most legacy v0.3.4 panels and adding cross-cutting UX polish across all surfaces. Per the odd-minor pre-release convention, `0.7.0` is a pre-release; the next stable release is `1.0.0`.

### Added

- **Plugin Traces panel** — Split-pane interface with timeline waterfall, trace-level management, volume warnings, filter bar, age-based cleanup, date-range filters, and Maker Portal links.
- **Metadata Browser panel** — Split-pane entity explorer with five-tab detail (Attributes, Relationships, Keys, Privileges, Choices), global option-set aggregation, per-panel environment picker with search/filter.
- **Connection References panel** — Status badges (Connected / Error / N/A), detail pane with related flows, orphan detection.
- **Environment Variables panel** — Type-aware editing, override / missing-value indicators, persisted solution filter.
- **Web Resources panel** — Type-color badges, solution filtering, text-only toggle, publish-selected button, modified-on detection, binary-type protection.
- **Import Jobs panel** — Search bar, Operation Context column, record count with filtered-status display.
- **Shared `SolutionFilter` component** — Reused across multiple panels.
- **Session persistence for panel state** — Solution-filter selections restored across sessions via `globalState`.
- **Environment color theming** — a 3-pixel top border on panel toolbars driven by environment type (Dev / Test / Prod) and a 4-pixel left border driven by per-environment color, with per-panel persistence.
- **Status-bar profile indicator** — Shows the active profile name and supports click-to-switch via a quick pick; hidden when the daemon is not ready.
- **Environment Details command** — Org and connection info for the active environment (guarded against non-active selection).
- **`ListResult<T>` and `DataTable` upgrades** — Virtual scrolling for large result sets, three-state column sorting with `sortValue` support for dates/numbers, cell selection plus `Ctrl+A`/`Ctrl+C` TSV copy via `SelectionManager`, header styling, row striping, cell tooltips, full-row search matching. All eight panels gain `findWidget` and `retainContextWhenHidden`.
- **Query hints banner** — RPC response now includes `dataSources` and `appliedHints`; webview renders a cross-environment banner when multi-profile queries are detected.
- **Environment-variable authentication** — CI/CD via `PPDS_CLIENT_ID`, `PPDS_CLIENT_SECRET`, `PPDS_TENANT_ID`, `PPDS_ENVIRONMENT_URL`. Stateless and takes precedence over profiles.

### Changed

- **All eight panels** — UX audit fixes (28 findings): search bars added to Import Jobs, Plugin Traces, Connection References, Environment Variables, Web Resources; Managed/Visible toggles for Solutions; status text labels (e.g., `Unknown` instead of `N/A`); ISO timestamp formatting; expandable detail rows with chevron toggles; `X of Y` record count display; Maker Portal buttons on Solutions and Plugin Traces; title-case headers (no uppercase transform).
- **FetchXML parsing** — Lazy regex for multi-entity queries, performance improvement.
- **CSS class standardization** — `.panel-content` → `.content` in `PluginsPanel` and `PluginTracesPanel` for naming consistency.
- **`IMetadataService` consumption** — Renamed to `IMetadataQueryService` ahead of forthcoming `IMetadataAuthoringService` UI.

### Fixed

- **Multi-panel webview targeting** — Targets the active panel correctly.
- **Environment-type resolution** — Reads from config when rendering toolbar borders.
- **Webview message handlers** — Guarded against VS Code internal messages.
- **Daemon binary shadow-copy** — In debug mode, prevents file-locking issues during reinstalls.
- **Profile status bar** — Shows a friendly name for unnamed profiles.
- **FetchXML nested-filter parsing** — Documented edge case and limitation.
- **CSS reset** — `box-sizing` reset applied globally across all panels.

## [0.5.0] - 2026-03-03

Complete ground-up rebuild of the extension. The new architecture uses a thin VS Code UI layer that delegates all operations to the `ppds serve` daemon via JSON-RPC, replacing the previous self-contained approach.

### Added

- Profile management — create, delete, rename, select profiles from the sidebar
- Environment discovery — browse and select Dataverse environments
- Solutions browser — explore solutions with expandable component groups
- Dataverse notebooks (.ppdsnb) — SSMS-like query experience with SQL and FetchXML
- SQL IntelliSense — autocomplete for tables and columns
- FetchXML IntelliSense — autocomplete for elements and attributes
- FetchXML syntax highlighting
- Data Explorer — webview panel for quick ad-hoc queries
- Query history — automatic persistence of executed queries
- Results export — save query results as CSV or JSON
- Environment status bar indicator
- Virtual scrolling for large result sets

### Changed

- Architecture: thin UI layer delegating to `ppds serve` daemon via JSON-RPC (was self-contained with direct Dataverse API calls)
- Build system: esbuild (was webpack)
- Test framework: Vitest + Playwright (was Jest)
- Authentication: managed by CLI profiles (was MSAL in-extension)

### Removed

- Direct Dataverse API calls (now handled by daemon)
- In-extension MSAL authentication (now managed by CLI)
- Plugin Trace viewer (re-added in 0.7.0)
- Connection References viewer (re-added in 0.7.0)
- Environment Variables viewer (re-added in 0.7.0)
- Metadata Browser (re-added in 0.7.0)
- Web Resources viewer (re-added in 0.7.0)
- Import Job viewer (re-added in 0.7.0)

## [0.3.4] - 2026-01-01

_Last stable release of the legacy architecture. See [archived repository](https://github.com/joshsmithxrm/power-platform-developer-suite/tree/archived) for full history._

[Unreleased]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Extension-v2.0.1...HEAD
[2.0.1]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Extension-v2.0.0...Extension-v2.0.1
[2.0.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Extension-v1.6.3...Extension-v2.0.0
[1.6.3]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Extension-v1.6.2...Extension-v1.6.3
[1.6.2]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Extension-v1.6.1...Extension-v1.6.2
[1.6.1]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Extension-v1.6.0...Extension-v1.6.1
[1.6.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Extension-v1.4.1...Extension-v1.6.0
[1.4.1]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Extension-v1.4.0...Extension-v1.4.1
[1.4.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Extension-v1.2.0...Extension-v1.4.0
[1.2.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/releases/tag/Extension-v1.2.0
