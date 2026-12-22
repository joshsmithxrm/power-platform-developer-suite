# PPDS for VS Code

![PPDS for VS Code. Dataverse notebooks, plug-ins, and traces.](media/marketplace-overview.png)

Query Microsoft Dataverse in a VS Code notebook. When a Power Platform plug-in fails, inspect its trace and registration in the same editor. **PPDS for VS Code** is the editor extension in Power Platform Developer Suite (PPDS).

[Read the docs](https://joshsmithxrm.github.io/ppds-docs/) · [Set up authentication](https://joshsmithxrm.github.io/ppds-docs/docs/guides/authentication) · [Connect an AI agent](https://joshsmithxrm.github.io/ppds-docs/docs/reference/mcp)

## Zero-config install

Install the extension and open **PPDS** in the activity bar. The extension bundles the PPDS CLI daemon for your operating system. Sign in with a profile that has access to your Dataverse environment. See [platform requirements](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/docs/maintainers/RELEASE.md#distributed-native-runtime) for supported systems.

### Run your first query

1. Run **PPDS: New Notebook** from the Command Palette.
2. Choose **Select Notebook Environment** in the toolbar and confirm the target.
3. Run this read-only query in a SQL cell.

```sql
SELECT TOP 1 name, accountid FROM account
```

The result shows up to one account visible to your profile. Check the environment shown with the result, then save the `.ppdsnb` notebook to repeat the investigation. You can also run FetchXML in a notebook cell.

## Features

| When you need to… | Open |
| --- | --- |
| Explore records or export query results | Data Explorer |
| See the exception from a failed plug-in and find the step that ran | Plugin Traces and Plugin Registration |
| Check a table, column, relationship, or choice | Metadata Browser |
| Inspect a solution and follow its components | Solutions and Web Resources |
| Check how a flow connects or which value an environment overrides | Connection References and Environment Variables |
| Inspect the status of a solution import | Import Jobs |

The panel picker shows an unnamed profile as `[2]`, a literal name as `Profile 2`, and the numeric name `2` at index 5 as `[5] 2`.

Use **Select Notebook Environment** to bind each notebook independently. **Use session default** removes that binding. A running query keeps the identity and environment it started with. The first run against Production or an Unknown environment asks for acknowledgement. Panels ask before they write to such an environment, and name it in the question.

## PPDS CLI

The extension starts its bundled daemon and communicates with it over local RPC. To repeat a task from a terminal or CI job, use the standalone [PPDS CLI](https://joshsmithxrm.github.io/ppds-docs/docs/reference/cli). Check the active profile and environment before running the command.

## Work with an AI agent through PPDS MCP

Configure the companion **PPDS MCP** server (`ppds-mcp-server`) in your agent host to give it Dataverse tools. **PPDS Skills** supply workflow instructions for agents that use the CLI or MCP. With a profile selected, try asking, “Which environment am I connected to, and which columns identify an account?” Check the result in Metadata Browser.

[Configure the MCP server](https://joshsmithxrm.github.io/ppds-docs/docs/reference/mcp) · [Install PPDS Skills](https://joshsmithxrm.github.io/ppds-docs/docs/getting-started/ai-agent-skills)

## Part of PPDS

- [PPDS CLI](https://joshsmithxrm.github.io/ppds-docs/docs/reference/cli) runs commands in a shell or pipeline.
- [PPDS MCP](https://joshsmithxrm.github.io/ppds-docs/docs/reference/mcp) exposes Dataverse tools to an MCP client.
- [PPDS .NET SDK](https://joshsmithxrm.github.io/ppds-docs/docs/reference/libraries) provides NuGet libraries for C# applications.

[Source code](https://github.com/joshsmithxrm/power-platform-developer-suite) · [Report an issue](https://github.com/joshsmithxrm/power-platform-developer-suite/issues) · [MIT license](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/LICENSE)
