# Smithbox Remote Control

An HTTP remote control for the Smithbox Map Editor, so scripts and automation (including AI agents) can load projects and
maps, move the camera, take lit screenshots of the viewport, inspect and place parts, and run checks such as walkability,
line of sight or gap scans, without clicking through the UI.

It is a separate assembly, `Smithbox.Remote.dll`, that is loaded into an unchanged [Smithbox](https://github.com/vawser/Smithbox)
at start-up. Without a port it does nothing. It is not part of Smithbox and not maintained by Smithbox's author; it builds
against the Smithbox version in `SMITHBOX_REF` (a commit, tag or branch). It needs `Smithbox.FrameUpdated` and
`VulkanViewport.Snapshot`, which are on Smithbox's `main` since 2026-11-19 and not yet in a release (2.2.6 is from
2026-09-20 and lacks them, along with the collision and lightmap classes the checks use).

## How it attaches

It only uses public Smithbox APIs, no patching:

- `StartupHook.cs`: the .NET startup hook (`DOTNET_STARTUP_HOOKS`) loads the assembly before Smithbox's `Main`.
- `RemoteHooks.cs`: subscribes to `Smithbox.FrameUpdated`, starts the server on the first frame, then runs one step of the
  current command per frame on the main thread, and adds the port to the window title.
- Screenshots use the viewport's own snapshot (`VulkanViewport.Snapshot`): the tone mapped scene (with FXAA when it is on),
  without ImGui, gizmos or overlays.

Files: `RemoteControl.cs` (server, basic commands, help texts), `RemoteDesigner.cs` (placing and editing parts),
`RemoteTools.cs` (checks, search, MSB data), `RemoteEntries.cs` (regions, events, inspect, bookmarks), `RemoteSurvey.cs`
(render mesh rays, capsule-path, profile, scatter), `RemoteMedia.cs` (batch, shot-compare, flythrough),
`ViewportLabels.cs` (part names drawn into screenshots).

## Build

Prebuilt `Smithbox.Remote.dll` for the Smithbox version in `SMITHBOX_REF` are on the
[releases page](https://github.com/tvhdev/Smithbox.Remote/releases) (zip for Windows with `Smithbox-Remote.cmd`, tar.gz for
Linux). They only work with a Smithbox built from that version. `.github/workflows/release.yml` builds them on a `v*` tag.

Docker image (Linux, CPU rendering with Mesa llvmpipe) and a Windows build of Smithbox with the extension; Smithbox is
fetched from GitHub at the ref in `SMITHBOX_REF`:

```
./build.sh        # image smithbox-remote, Windows build in out/win-x64
```

Only the extension, with the Smithbox sources in `smithbox/` next to it (or anywhere, with `-p:SmithboxSrc=<Smithbox>/src`):

```
git clone https://github.com/vawser/Smithbox smithbox && git -C smithbox checkout $(cat SMITHBOX_REF)
dotnet build Smithbox.Remote.csproj -c Release-win      # or Release-linux
```

Then put `Smithbox.Remote.dll` from `bin/Release-win/net10.0/` next to `Smithbox.Vulkan.exe`. The extension must be
built against the same Smithbox version it is loaded into.

## Run

Windows: put `Smithbox.Remote.dll` and `Smithbox-Remote.cmd` next to `Smithbox.Vulkan.exe` and start the `.cmd` (port 7780;
extra arguments go to Smithbox). It does no more than:

```
set DOTNET_STARTUP_HOOKS=%~dp0Smithbox.Remote.dll
start "" "%~dp0Smithbox.Vulkan.exe" --remote-port 7780
```

`--remote-port N` or the environment variable `SMITHBOX_REMOTE_PORT` turns the server on. `--remote-role <text>` only adds a
label to the window title, useful with several instances. The server listens on `127.0.0.1` only. Screenshots and other
files go into the project, the temp folder or folders allowed with `--remote-roots` (see Security).

Docker (port 7790 inside the container; reach it with `docker exec`):

```
docker run -d --name sb --user 1000:1000 \
  -v <smithbox-home>:/home/sb -v <project>:/project -v <game-data>:/game:ro \
  -v <output>:/out -e SMITHBOX_REMOTE_ROOTS=/out \
  smithbox-remote --remote-role Docker
```

Smithbox needs a project in `<smithbox-home>/.local/share/Smithbox/Projects/<GUID>.json` with container paths, e.g.

```json
{
  "ProjectGUID": "00000000-0000-4000-8000-000000000001",
  "ProjectName": "my-project",
  "ProjectPath": "/project",
  "DataPath": "/game",
  "ProjectType": 6,
  "AutoSelect": true,
  "EnableMapEditor": true
}
```

`ProjectType` is the number from `ProjectType.cs` (6 = Bloodborne, 8 = Elden Ring, ...). `entrypoint.sh` writes a configuration
with `Interface_Scale_by_DPI: false` if there is none (SDL reports no DPI under Xvfb, which would give a font size of 0).
Smithbox loads the last used project at start; send `wait` before the first real command.

## Calling it

Requests are `GET` or `POST /<command>`, arguments as query parameters or as a JSON object body. The answer is a JSON object
with `ok`; on errors it has `error` and the warnings Smithbox logged meanwhile. Commands run one at a time on the main thread.

```
curl -s -G http://127.0.0.1:7780/status
curl -s -G http://127.0.0.1:7780/help --data-urlencode cmd=screenshot
curl -s -X POST http://127.0.0.1:7780/map-load -d '{"map":"m10_00_00_00"}'
```

`remote.sh` wraps this (`SMITHBOX_REMOTE_PORT`, or `SMITHBOX_DOCKER=<container>` for a container, or `SMITHBOX_REMOTE_WSL=1` for a Smithbox running on Windows while the script runs in WSL):

```
R=./remote.sh
$R project-load name=my-project
$R map-load map=m10_00_00_00
$R wait settle=10
$R cfg name=Viewport_Render_Mode value=1                       # game lighting instead of fullbright
$R filter hide=Collision,Region,Light,Debug,Navmesh            # clean images
$R camera pos=130,-18,160 lookat=130,-19,176 fov=55
$R screenshot path=shots/a.png settle=3                        # relative paths start at the current folder; in Docker a path under a bind mount
                                                               # becomes the container path, with SMITHBOX_REMOTE_WSL=1 a Windows path
$R leak-scan points=@points.json                               # key=@file reads the value from a file
$R screenshot path=/tmp/shots/b.png labels=true                # part names drawn into the image, positions in labels[]
```

`remote.sh` exits with 1 when the answer does not contain `"ok":true` (the answer is printed anyway).

`GET /help` lists every command with its arguments; `/help?cmd=<command>` shows one.

### Commands

- Basics: status, projects, project-load, maps, map-load, map-unload, map-save, wait, camera, select, frame, entities, cfg,
  cfg-list, window, command (a Map Editor command such as map/select/...), screenshot, log, filter.
- Parts: part-list, part-add, part-move, part-delete, group-copy, place-on, align, set, floor, ray, bbox, pick, undo, redo,
  model-preview. Each change is one Smithbox action, so undo and redo work as in the editor.
- Regions and events: region-add, region-move, region-delete, region-new, region-list, event-new, event-set, event-list.
- Checks: leak-scan (gap mode views: flat render with a magenta background), plan/section, diff, overlap, free-spot, los,
  capsule-path (walkable path for a capsule over the collision), profile, lightmap-check, texture-check, inspect.
- Overlay: draw (shapes in world coordinates drawn onto screenshots, see below).
- Search: find-model, model-search.
- MSB edits as data: ops-mark, ops-export, ops-apply.
- Media and batches: batch (several commands as one undo step), shot-compare, flythrough (GIF, or MP4 with ffmpeg), bookmark,
  scatter.

Responses of editing commands contain `record`/`records` (and `unrecords` for undo), so a client can keep its own log of
placements and replay it elsewhere.

### Why there is no MCP server

AI agents use this API through their shell (`curl`, `remote.sh`, small scripts). An MCP server on top of it was considered
and left out on purpose:

- **Scripts do the bulk work.** A check round or a contact sheet is 30-100 calls (camera, screenshot, checks). A script
  sends them in one run, and the agent looks at the result once. MCP tools can only be called by the model, one turn per
  call, so the same round would cost dozens of turns and push every intermediate answer through the context. Shell
  scripts, build steps and other tools could not use an MCP server at all.
- **Context cost.** About 70 commands with their arguments become several thousand tokens of tool schemas, loaded into
  every agent's context on every turn whether it needs Smithbox or not. With HTTP an agent reads `/help?cmd=<command>`
  only for the command it uses.
- **One instance per agent.** Each agent works with its own Smithbox (several containers in parallel). MCP servers are
  configured per client, not per task, so every tool would need an extra instance argument or each agent its own server
  entry. Here the port or container name in an environment variable is enough.
- **Long commands.** `map-load` takes 30-60 s on large maps, some checks longer. MCP clients often give up on a tool call
  after about a minute; with curl the client sets the limit (`--max-time`).
- **Images need no special channel.** Screenshots are files; an agent that can read images reads the PNG. For many views,
  one contact sheet costs less context than many inline images.
- **Less to secure.** One loopback HTTP server with the checks under Security. An MCP bridge would be another process
  that can drive Smithbox and needs the same care.

If a client can only use MCP, a thin bridge with a few generic tools (run a command with arguments, take a screenshot,
show help) over this HTTP API is a short script and needs no change here.

## Tips

- Screenshots wait until nothing loads and then `settle` frames (default 10; 2-3 is enough in Docker). The Map Editor must be
  visible; the command brings it to the front itself.
- Speed per view (camera + screenshot), measured on a mid-size map: Windows with a GPU about 1 s; Docker 1600x900 with
  `settle=10` 7-10 s, with `settle=3` and `window width=960 height=540` about 2.3 s. For many views, send them in one script
  run and look at the results together rather than one round trip per view.
- Docker: the server log goes to stdout (`docker logs <container>`, lines with ` remote `: number, command, arguments, result
  and duration); `-e SMITHBOX_REMOTE_LOG=0` turns it off. Idle Smithbox renders continuously and uses about one CPU core.
- Docker: after `docker restart` Xvfb does not start (stale lock file); create a new container instead.
- Docker: the first command after start can see a wrong viewport size until the Map Editor is in front.
- Bloodborne under llvmpipe: with `Viewport_Render_Mode 1` the image can turn white while distance, volumetric and BB fog are on.
- Modal Smithbox dialogs block the remote control. Builds that have `LightAtlasResolver.DefaultEntryAnswerOverride` let part
  commands answer the light atlas question (`addAtlas=`) without a dialog.
- Optional members, used when the Smithbox build has them: `SceneRenderPipeline.MapEnvCubeName` (`envCube` in `status`),
  `DolLightmapBank.ModelLightFactor` (`lm-preview`, otherwise it reports that it is not supported) and the baked map code
  fallback of the lightmap index (`onlyFallback` in `lightmap-check`/`inspect`). Both commands read the lightmap index's
  private members by reflection and may need an update when Smithbox changes it.

### Drawing shapes

`draw` keeps shapes in layers and `screenshot` draws them onto the image. It is an overlay on the picture only: nothing in the maps or
the scene changes, and shapes are drawn on top (parts in front of them do not hide them).

```
$R draw op=add layer=plan shapes='[
  {"type":"box","min":[-4,-2,8],"max":[4,6,16],"color":"orange","label":"hall A"},
  {"type":"line","a":[0,2,0],"b":[0,2,20],"color":"red","width":3},
  {"type":"path","points":[[2,0,2],[4,0,6],[2,0,10]],"color":"magenta"},
  {"type":"sphere","center":[6,3,12],"r":2,"color":"cyan"},
  {"type":"arrow","a":[-6,2,4],"b":[-6,2,14],"color":"green"},
  {"type":"text","at":[0,8,10],"text":"square 1","color":"yellow"}]'
$R screenshot path=/tmp/shots/plan.png                  # draws all layers; layers=plan,check picks some, shapes=false none
$R screenshot path=/tmp/shots/one.png draw='[{"type":"point","at":[0,2,10]}]'   # for this image only, nothing stored
$R draw op=save file=/tmp/shots/plan.json               # also op=load [keep=true], op=list [full=true], op=clear [layer=plan]
```

Types: `line`, `arrow` (`a`, `b`), `path` (`points`, `closed`), `box` (`min`, `max` or `center`, `size`, `yaw`), `sphere` and `circle`
(`center`, `r`), `point` (`at`), `text` (`at`, `text`). Every shape takes `color` (red, green, blue, yellow, magenta, cyan, white, orange,
black, `#rrggbb` or `[r,g,b]`), `width` (1-8), `label` and `layer`. `capsule-path draw=true` puts the way, narrow spots, start, goal and the
place where it stops into the layer `capsule-path`.

## Security

The server is meant for scripts on the same machine. It listens on `127.0.0.1` only and is off unless a port is given.
On top of that (`RemoteSecurity.cs`):

- **No web pages:** requests with a `Host` other than `127.0.0.1`/`localhost`/`[::1]` and the port (DNS rebinding), with an
  `Origin` header, or with `Sec-Fetch-Site` other than `none` are refused with HTTP 403. curl and scripts send none of these;
  a URL typed into the browser's address bar still works.
- **Files only in allowed folders:** every file argument (`path`, `dir`, `file`, `faces`, `ref`, `out`, `before`, `after`)
  must be an absolute path inside the loaded project, the system temp folder, or a folder given with
  `--remote-roots <dirs>` / `SMITHBOX_REMOTE_ROOTS` (separated by `;` on Windows, `:` elsewhere). `ref=` may also read from
  the game data. `..` and symbolic links are resolved before the check.
- **Optional token:** with `--remote-token <secret>` or `SMITHBOX_REMOTE_TOKEN`, every request needs it as the
  `X-Smithbox-Token` header (or `token=`). Use it on machines shared with other users. `remote.sh` sends
  `SMITHBOX_REMOTE_TOKEN` when it is set.
- `cfg` does not set string settings to paths, and `command` only passes on Map Editor commands (`map/...`).
- Regular expressions in filter arguments time out after 2 s, so a filter cannot hang Smithbox.

Anyone who can call the server can still change and save the loaded maps; that is its purpose. Start it only when you need it.

## License

GPL-3.0, like Smithbox, whose assemblies this extension links against (see `LICENSE`).
