# Docker quickstart

With Docker Engine and Docker Compose installed, run this from the repository root:

```bash
docker compose up -d --build --wait
```

With the image and PostgreSQL layers cached, allow about 30 seconds for startup.
The first build also downloads the base images and restores NuGet packages.
Open the [Memory Workbench UI](http://127.0.0.1:5117/) when Compose reports both
services healthy. PostgreSQL uses a named volume and has no published host port.

## Connect an MCP client

Use Streamable HTTP at `http://127.0.0.1:5117/mcp` from a client running on the
same machine. The standalone stack is for local evaluation and accepts local
calls without credentials.

- **GitHub Copilot**. Add an HTTP server named `memory-workbench` through
  **MCP: Add Server** in VS Code and select **Copilot Global** for personal
  configuration. For manual setup, merge this entry into the Copilot MCP
  configuration. [Copilot MCP configuration reference](https://code.visualstudio.com/docs/agents/reference/mcp-configuration)

  ```json
  {
    "mcpServers": {
      "memory-workbench": {
        "type": "http",
        "url": "http://127.0.0.1:5117/mcp",
        "tools": ["*"]
      }
    }
  }
  ```

- **Codex**. Register the server from your terminal.

  ```bash
  codex mcp add memory-workbench --url http://127.0.0.1:5117/mcp
  ```

- **Cursor**. Merge this into `~/.cursor/mcp.json` for personal use or
  `.cursor/mcp.json` in the project.

  ```json
  {
    "mcpServers": {
      "memory-workbench": {
        "url": "http://127.0.0.1:5117/mcp"
      }
    }
  }
  ```

## Verify reads in the UI

1. Ask the client to call `get_project_context` with `project` set to an exact
   unused scope such as `docker-trial`. The response should abstain.
2. Click **Refresh** in the UI. **All Scopes** and the `docker-trial` scope
   should show one **Read**, zero **Hits**, and a **Last read** time. Recording
   runs in the background. Refresh again if the call just finished.
3. Ask the client to call `submit_memory_observation` in `docker-trial` with
   a unique submission ID, a short synthetic observation, and a synthetic
   source reference. Wait for the UI to show the observation as **Active**.
4. Call `get_project_context` again for `docker-trial`, then refresh the UI.
   The scope should show two reads and one hit. The returned memory should
   show one read and a last-read time in its row and inspector.

A hit means the response includes a current reviewed finding or active memory.
The counters measure retrieval and confer no authority on the returned content.

## Configure or stop the stack

Set variables in your shell or a Compose `.env` file before startup.

| Variable | Default | Purpose |
| --- | --- | --- |
| `MWB_PORT` | `5117` | Host loopback port. Update the UI and MCP URLs when changing it. |
| `MWB_IMAGE` | `memory-workbench:local` | Workbench image tag. With a prebuilt tag, use `docker compose up -d --no-build --wait`. |
| `MWB_POSTGRES_PASSWORD` | `workbench-local` | Database password. Use a URL-safe value when initializing a new volume. Existing volumes retain their database password. |
| `MWB_SEMANTIC_CURATOR_ENABLED` | `false` | Uses deterministic curation by default. A semantic provider requires a separately configured CLI. |
| `MWB_METRICS_ENABLED` | `false` | Controls metrics export. |

Use `docker compose down` to stop the stack and keep its data. Use
`docker compose down --volumes` only when you want to delete that stack's data.
