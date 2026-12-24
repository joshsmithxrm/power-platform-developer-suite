# `ppds-mcp-server` — tool reference

<!-- GENERATED from a live tools/list call against ppds-mcp-server 2.0.0-rc.3. -->
<!-- Do not edit by hand. Regenerate: python tools/capture_mcp_tools.py && python tools/generate_flag_tables.py -->

Captured from the released **ppds-mcp-server 2.0.0-rc.3** (15 tools). Any `ppds_*` tool not listed here does not exist on this server version.

| Tool | Description |
|------|-------------|
| `ppds_auth_who` | Get the current authentication profile context including identity, connected environment, and token status. Use this to understand which Dataverse environment queries will run against. |
| `ppds_data_schema` | Get the schema (fields/attributes) for a Dataverse entity. Returns attribute names, types, and metadata. Use this to understand entity structure before querying. |
| `ppds_env_list` | List available Dataverse environments. Use this to discover which environments are accessible with the current authentication profile. The currently selected environment is marked with isActive=true. |
| `ppds_env_select` | Select a Dataverse environment for subsequent queries. Name the environment exactly (any case) by URL (e.g., 'https://contoso.crm.dynamics.com'), host, display name (e.g., 'Contoso Production'), unique name, URL name or ID; part of a name or URL is refused, and so is a name more than one environment carries. All subsequent ppds tools will use this environment. |
| `ppds_metadata_entities` | Lists all entities (tables) in the connected Dataverse environment. Returns entity logical names, display names, schema names, and ownership type. Use this to discover available entities before querying with ppds_metadata_entity for full details. |
| `ppds_metadata_entity` | Get detailed metadata for a Dataverse entity including attributes, relationships, and keys. Use this to understand entity structure, field types, and how entities relate to each other. |
| `ppds_plugin_traces_get` | Get detailed information about a specific plugin trace including the full message block (trace output) and exception details. Use the trace ID from ppds_plugin_traces_list. |
| `ppds_plugin_traces_list` | List plugin trace logs from Dataverse. Use this to find plugin execution logs, identify errors, and debug plugin behavior. Requires trace logging to be enabled in the environment. |
| `ppds_plugin_traces_timeline` | Build an execution timeline showing all plugin executions for a single transaction. Use the correlationId from ppds_plugin_traces_list to see how plugins chain together and identify performance bottlenecks. |
| `ppds_plugins_get` | Get detailed information for a specific plugin registration entity (assembly, package, type, step, or image). Use ppds_plugins_list first to discover entity names/IDs. |
| `ppds_plugins_list` | List registered plugin assemblies in the Dataverse environment. Shows plugin types and their registered steps (message/entity/stage combinations). By default excludes hidden system assemblies and Microsoft.* assemblies. |
| `ppds_query_fetch` | Execute a FetchXML query against Dataverse. Use this when you have raw FetchXML or need advanced query features not available in SQL. Prefer ppds_query_sql for simpler queries. |
| `ppds_query_sql` | Run one read-only SQL SELECT against Dataverse, which executes it itself (T-SQL through the TDS endpoint). Supports JOINs, subqueries, UNION, GROUP BY, window functions, TOP and OFFSET/FETCH. Not supported: statements that write, WITH, and more than one statement. Choice and lookup labels are separate columns with 'name' added, such as statecodename. Example: SELECT name, statecodename, revenue FROM account WHERE statecode = 0 ORDER BY revenue DESC |
| `ppds_solutions_components` | Get components of a Dataverse solution. Returns entities, workflows, plugins, and other components. Use the solution id from ppds_solutions_list. Optionally filter by component type code. |
| `ppds_solutions_list` | List Dataverse solutions for the current environment. Shows solution name, version, publisher, and managed status. Use includeManaged to also show managed (system) solutions. |
