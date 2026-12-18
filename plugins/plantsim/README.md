# PlantSim plugin

Design and run simulated demo plants with PlantSim (the Flow Data Simulator) from Claude
Cowork or Claude Code. Claude interviews you about the demo, writes the PlantSim design file
with you, checks and previews it, and after your approval builds the plant over the PlantSim
MCP server. The plant's Postgres tables and Historian tags then run live from one engine, and
its stories recur so the demo stays current.

## Skills

| Skill | Use it to |
| --- | --- |
| `design-demo-plant` | Run the interview, write `design.json`, validate, preview, build, save the integration spec |
| `run-demo-plant` | Before a demo: latest story occurrences, data checks, the presenter's demo guide; pause, change or remove a plant |

Files go to `plantsim-designs/<Simulation>/` in the session's folder: `brief.md`,
`design.json`, `preview.md`, `integration-spec.md`, `demo-guide.md`.

## Setup

The plugin connects to the PlantSim MCP server (no sign-in; it answers only on the host's
network). Its address is asked for at install; the default is the Mac Mini:
`http://jeffs-mac-mini.local:8480/mcp`. The computer running Claude must be on that network.

If the tools do not appear or calls fail:
- check `http://jeffs-mac-mini.local:8480/api/health` in a browser;
- 421 `web.host_not_allowed`: the host name you used is not in the container's
  `FLOWSIM_WEB_ALLOWED_HOSTS` (LAN names and 192.168.8.124 are; the Tailscale name is not);
- Claude Code alternative: `claude mcp add --transport http plantsim http://jeffs-mac-mini.local:8480/mcp`.

## Safety

Nothing is built, rebuilt or removed without your yes in the conversation; rebuilding and
removing need an explicit confirmation because they delete the plant's tables and tag
history. PlantSim only touches plants it built. No secrets are asked for or written: the
integration spec says where the Connect read-only password lives, and you type it yourself.

## Versions

- 1.0.0 (2026-12-18): first release, for PlantSim 3.0.0-rc.2.
