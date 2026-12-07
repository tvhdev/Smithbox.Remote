# Smithbox Remote Control

An HTTP remote control for the Smithbox Map Editor, so scripts and automation (including AI agents) can load projects and
maps, move the camera, take lit screenshots of the viewport, inspect and place parts, and run checks such as walkability,
line of sight or gap scans, without clicking through the UI.

It is a separate assembly, `Smithbox.Remote.dll`, that is loaded into an unchanged [Smithbox](https://github.com/vawser/Smithbox)
at start-up. Without a port it does nothing. It is not part of Smithbox and not maintained by Smithbox's author; it builds
against the Smithbox version in `SMITHBOX_REF` (a commit, tag or branch), currently the release **Smithbox 3.0.0**
(2026-11-29). It needs `Smithbox.FrameUpdated` and `VulkanViewport.Snapshot`, which Smithbox has since 3.0.0; 2.2.6 and older
lack them, along with the collision and lightmap classes the checks use.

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
`ViewportLabels.cs` (part names drawn into screenshots), `RemoteDraw.cs` (draw), `RemoteRays.cs` (rays), `RemoteSurfaceGap.cs`,
`RemoteSurfaces.cs`, `RemoteViewParts.cs`, `RemoteFallEdges.cs`, `RemoteWalkable.cs`, `RemoteValidate.cs`, `RemoteCollisionLoad.cs`,
`RemoteCapsuleBatch.cs`, `RemoteModelReload.cs` (analysis commands, see below), `RemoteCapsule.cs` (capsule grid and search shared by
capsule-path, capsule-path-batch, reach and fall-edges), `RemoteSecurity.cs` (caller and path checks); `smithbox-hidden.ps1` (Windows: start on an invisible desktop).

## Build

Prebuilt `Smithbox.Remote.dll` for the Smithbox version in `SMITHBOX_REF` are on the
[releases page](https://github.com/tvhdev/Smithbox.Remote/releases) (zip for Windows with `Smithbox-Remote.cmd`, tar.gz for
Linux). They only work with a Smithbox built from that version. `.github/workflows/release.yml` builds them on a `v*` tag.

| Smithbox.Remote | Smithbox |
| --- | --- |
| v1.0 | 3.0.0 (the official release, `Smithbox.Vulkan.exe` from Smithbox's releases page) |

For a newer Smithbox `main`, build the extension yourself against that commit (`-p:SmithboxSrc=`, see below). Smithbox `main`
after 3.0.0 keeps its settings and project list in `%LocalAppData%\Smithbox\v3` (Linux `~/.local/share/Smithbox/v3`), copied from
`Smithbox\` on its first start; 3.0.0 still uses `Smithbox\` itself.

Docker image (Linux, CPU rendering with Mesa llvmpipe) and a Windows build of Smithbox with the extension; Smithbox is
fetched from GitHub at the ref in `SMITHBOX_REF` (`docker/Dockerfile`):

```
./build.sh        # image smithbox-remote, Windows build in out/win-x64
```

To run it in Docker, use `docker/` (compose file, settings in `.env`, see [docker/README.md](docker/README.md)).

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

### Windows: start Smithbox on an invisible desktop

`smithbox-hidden.ps1` starts Smithbox on its own invisible Windows desktop object (not a virtual desktop): no window appears for the user,
no desktop switch happens, no keys are sent. Smithbox draws there as usual; screenshots of the remote control come from Smithbox's own
framebuffer, so they work the same. Useful when several instances run in the background (agents, CI) and must not disturb whoever sits at the PC.

```
powershell -NoProfile -ExecutionPolicy Bypass -File smithbox-hidden.ps1 start -exe C:\Smithbox\Smithbox.Vulkan.exe -wd C:\Smithbox `
  -hook C:\Smithbox\Smithbox.Remote.dll -args_ "--remote-port 7783"       # prints the PID (negative: Win32 error code)
powershell -NoProfile -ExecutionPolicy Bypass -File smithbox-hidden.ps1 close -procid <PID> -wait 60   # gone | running | no-windows
```

- `-hook` sets `DOTNET_STARTUP_HOOKS` for the new process (the remote control DLL); without it nothing is set.
- `close` posts WM_CLOSE to every window of the process on that desktop, so Smithbox saves its settings and exits normally. Closing the main window
  from another desktop (for example with `CloseMainWindow`) does not reach it, use `close`.
- `test` is like `start` but waits `-wait` seconds and prints whether the process is still running (for troubleshooting a start that dies).
- `-deskname` changes the name of the desktop object (default `smithbox-hidden`); instances started with the same name share one hidden desktop.
- The program cannot be seen or clicked while it runs there. To look at it, use `screenshot` through the remote control, or start it normally.
- Tested with Windows 11; the desktop object lives until the last process on it exits.

Docker: `docker/` has a compose file; fill in `.env` and run `docker compose up -d --build` there
([docker/README.md](docker/README.md)). The server listens on port 7790 inside the container; `remote.sh` reaches it with
`SMITHBOX_DOCKER=<container>`. Without compose:

```
docker run -d --name sb --user 1000:1000 \
  -v <smithbox-home>:/home/sb -v <project>:/project -v <game-data>:/game:ro \
  -v <output>:/out -e SMITHBOX_REMOTE_ROOTS=/out -e SMITHBOX_PROJECT_TYPE=BB \
  smithbox-remote --remote-role Docker
```

With `SMITHBOX_PROJECT_TYPE` (game name such as `BB` or `ER`, or the number from `ProjectType.cs`) the container writes a
project for `/project` and `/game` on first start. Without it, Smithbox needs a project in
`<smithbox-home>/.local/share/Smithbox/Projects/<GUID>.json` (Smithbox main after 2026-11-30: `Smithbox/v3/Projects/`, copied from
`Smithbox/` on its first start) with container paths, e.g.

```json
{
  "ProjectGUID": "00000000-0000-4000-8000-000000000001",
  "ProjectName": "my-project",
  "ProjectPath": "/project",
  "DataPath": "/game",
  "ProjectType": 6,
  "AutoSelect": true,
  "EnableMapEditor": true,
  "EnableParamEditor": true
}
```

`ProjectType` is the number from `ProjectType.cs` (6 = Bloodborne, 8 = Elden Ring, ...). `EnableParamEditor` loads the param bank; without it (Smithbox's default is false) `validate` cannot check param references and says so in `paramNote`. `docker/entrypoint.sh` writes a configuration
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
$R screenshot path=/tmp/shots/b.png labels=true                # numbered marks on visible parts, names in a legend, positions in labels[]
$R screenshot path=/tmp/shots/c.png labels=names               # part names next to each point
```

`remote.sh` exits with 1 when the answer does not contain `"ok":true` (the answer is printed anyway).

`GET /help` lists every command with its arguments; `/help?cmd=<command>` shows one.

### Commands

- Basics: status, projects, project-load, maps, map-load, map-unload, map-save, model-reload, wait, camera, select, frame, entities, cfg,
  cfg-list, window, command (a Map Editor command such as map/select/...), screenshot, log, filter.
- Parts: part-list, part-add, part-move, part-delete, group-copy, place-on, align, set, floor, ray, bbox, pick, undo, redo,
  model-preview. Each change is one Smithbox action, so undo and redo work as in the editor.
- Regions and events: region-add, region-move, region-delete, region-new, region-list, event-new, event-set, event-list.
- Checks: leak-scan (gap mode views: flat render with a magenta background), plan/section, diff, overlap, free-spot, los,
  capsule-path (walkable path for a capsule over the collision, with `maxDrop=` also across jumps down), profile, lightmap-check, texture-check, inspect.
- Analysis (see "Analysis commands"): rays (many rays per call), collision-load (use a triangle list as the collision), surface-gap
  (distance of a part's faces to its neighbours), surfaces (planes, open edges, loose pieces), mesh-export (triangles of a box as .npz), view-parts (which parts a camera sees),
  fall-edges (edges one can fall off), walkable (walkable area and islands), validate (Map Validator checks), capsule-path-batch
  (many capsule paths per call), reach (everything a capsule reaches from start points), `place-on check=true`.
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
black, `#rrggbb` or `[r,g,b]`), `width` (1-8), `label` and `layer`. `capsule-path draw=true` puts the way, narrow spots, jumps (`drops`), start, goal and the
place where it stops into the layer `capsule-path`.

## Analysis commands

Commands that answer geometry questions inside the running instance, which already has the maps, world matrices and triangle trees loaded
(one call instead of a script that rebuilds the scene). `help cmd=<name>` lists the arguments of each.

| Question | Command (example) |
|---|---|
| Many rays: lines of sight, ground at many points, wall distances | `rays file=rays.json target=both out=result.json` (each ray `{from,to}`, `{from,dir,max}` or `{x,z,y}`; result in columns `free, dist, part, point, normal`, with render meshes also `freeRender, ...`; 20,000 rays in about 1 s on a GPU instance) |
| Rays without writing a list | `rays grid='{"plane":"y","at":50,"min":[0,0],"max":[10,10],"step":0.25}'` (rays from a grid in a plane, columns `row, col`), `pairs='{"from":[[x,y,z],..],"to":"@/abs/points.json","maxDist":20}'` (every point A to every B, `fromIndex, toIndex`), `fan='{"points":[..],"dirs":16,"heights":[0.5,1,1.7],"max":1.5}'` (horizontal rays around each point, `point, height, angle`) |
| Layers along a ray, back faces | `rays ... hits=all` (all hits per ray: `hits[[dist,part]]`, `hitsRender[[dist,part,back]]`); `cull=report` (`backRender`: first render hit is a back face, `faceRender`: its front side); `cull=back` (the ray passes through back faces as in the game, up to 4; `backRender[[dist,part]]`, `throughBack`) |
| Run the collision commands against another triangle list (for example a simulated build) | `collision-load dir=<folder>` (`*.txt`, 9 numbers per row = one triangle in world coordinates, optional 10th = part index into `teile.json` `{"teile":[...]}`), `collision-load clear=true`; `capsule-path`, `floor`, `ray`, `los`, `rays`, `free-spot`, `profile`, `scatter` and `place-on` then use it; `status` shows `collisionSource` |
| Treat objects or extra boxes as collision | `collision-load objects=true` (or `objects=<regex model>`, `objectsSkip=<regex>`, `objectsMinHeight=`): the objects of the loaded maps as boxes (model box with the part's rotation, named `OBJ_<part>`; objects that already have collision only with `objectsAll=true`); `boxes=<file>` or `boxes=[{name,min,max}]` adds axis-aligned boxes (`BOX_<name>`). Without `dir=` they are added to the current collision, a repeated call replaces them |
| Does a part stand on something, float, intrude, leave a gap to a facade | `surface-gap name=^part$ side=-y` (also `both`, `front`, `back`, `x,y,z`): area per distance class 0-1.2 / 1.2-2.5 / 2.5-5 / 5-10 / 10-100 cm, `sunk`, `nothing`, neighbours hit |
| Place a part and check it in one call | `place-on ... check=true` measures the underside of the placed part like `surface-gap` |
| Which parts does a camera see, which part is under a pixel | `view-parts pose=<screenshot>_pos.json` or `pos=x,y,z lookat=x,y,z` or `camera=current`; `px=x,y size=1920x1080`: per part `percent, pixels, distMin, distMean, centerPct`, world box (ray grid with occlusion, no screenshot) |
| What the game shows without back faces, several views at once | `view-parts ... backfaces=true` (back faces are not drawn, as in game: per part `backPercent` and `behind`, what is seen through it); `poses=<list.json>` (pose files and `{name,pos,dir|lookat}`) or `pos=x,y,z yaws=0,90,180,270 [pitch=0]`: `views[]` per view and `partsAll` (in how many views, `percentMax`, `bestView`) |
| Planes, open edges and loose pieces of a part | `surfaces name=^part$ normal=any edges=open components=true`; `frame=local` in the model frame, `model=<map>/<model>` for an original model without a placed part, `byMesh=true` per mesh with material and diffuse texture |
| What of another part sits inside this part's box | `surfaces name=^part$ pair=<regex> [pairMax=50]` (only parts whose world box touches the box; triangles of the other parts inside the box with `inBox`, `area`, `depth`/`depthSide`/`deepest` = penetration to the nearest box side) |
| World-space triangles of a box for your own analysis (numpy) | `mesh-export min=x,y,z max=x,y,z [target=mesh|collision|both] [parts=<regex>] [out=<file.npz>]`; `np.load(out)`: `mesh_T` (n,3,3) with `mesh_part` into `mesh_names`/`mesh_maps`/`mesh_types`/`mesh_models`, `col_T` with `col_mesh` into `col_mesh_part`/`col_mesh_source`/`col_mesh_kind`, `col_material`; `winding=out` (default) turns render normals outward; `noModel` lists parts whose model is missing from the project |
| Find parts by type, model, description or position | `part-list types=Object model=^o12 desc=<regex> near=x,y,z radius=10` (sorted by distance) or `min=x,y,z max=x,y,z`; `box=true` tests and returns the world box of the render mesh |
| A route that needs jumps down (ledges, ramps with a drop) | `capsule-path from=x,y,z to=x,y,z maxDrop=4 stepHeight=0.6 min=x,y,z max=x,y,z` (default `maxDrop=0`: walking only; a jump needs room for the capsule at the take-off and at the landing; `dropCost` = path cost per metre fallen so it walks where it can; result `drops[]` with `x, y, z, landing, fall`, marked by `draw=true` and `path=<png>`). The search area is only from/to plus `pad`: for a detour give `min=`/`max=` as large as the route, otherwise it reports "not reachable" |
| Many routes in one call, regression against an earlier run | `capsule-path-batch file=ways.json maxDrop=4 out=result.json` (`{"ways":[{"name","from","to","part"}],"player":{"radius","height","tolerance"}}`; one flood per distinct start, all goals from it; per way `found, length, drops[]`, or `closest, closestDistance, blocked{reason,part,point}`); `reverse=true` checks each way backwards, `single=true` one A* search per way, `radius=0.4,0.6` one run per radius, `paths=true`, `narrow=true`, `simulate=true` (walks it with the walking controller), `strict=true` (a start off valid floor counts as not found), `expected=<earlier out file>` lists what changed |
| Everything reachable from a point | `reach seed=x,y,z[;x,y,z] maxDrop=4` (`states, areaM2, min/max, atFieldBorder`; `out=` all reached foot points) |
| Edges one can fall off | `fall-edges min=x,y,z max=x,y,z minDrop=3 draw=true` (runs of edges with drop height; `draw=true` draws them, see Drawing shapes); `seed=x,y,z` only edges on ground reachable from there; `along=<paths.json> dist=5` only edges near paths (for example `capsule-path-batch out=` with `paths=true`); `wall=true` drops edges with a wall or railing behind and narrow gaps |
| A replaced FLVER on disk | `model-reload [model=<regex>]` clears the cached triangles of the analysis commands; the rendered image is not reloaded |
| Walkable area, islands, can X be reached from Y | `walkable min=x,y,z max=x,y,z seed=x,y,z` (Recast as in Smithbox's navmesh generator; capsule defaults radius 0.4, height 1.8, climb 0.45 are not checked against any game) |
| Duplicate EntityIDs, references to missing collision or routes, param references | `validate [map=...] [crossMap=true]` (the checks of Smithbox's Map Validator without the UI) |

Notes: `surface-gap`, `surfaces` and `view-parts` use the render meshes (FLVER triangles), not the collision. In `surface-gap`, faces wound inwards
(normal pointing into the model) are detected with a short ray and flipped; `surfaces`, `view-parts backfaces=true` and `rays cull=` take the front
side from the FLVER winding (the cross product (b-a)x(c-a) points inward, also with a mirrored scale). Long commands compute in time slices that follow the frame time, so a slow software renderer
does not stall them. New file arguments (`file=`, `dir=`, `out=`, `pose=`, `poses=` and the pose files listed in it, `along=`, `boxes=`, `expected=`, `@file` in `rays` pairs/fan)
go through the same folder check as every other path (see Security); inline JSON values are not paths.

## Security

The server is meant for scripts on the same machine. It listens on `127.0.0.1` only and is off unless a port is given.
On top of that (`RemoteSecurity.cs`):

- **No web pages:** requests with a `Host` other than `127.0.0.1`/`localhost`/`[::1]` and the port (DNS rebinding), with an
  `Origin` header, or with `Sec-Fetch-Site` other than `none` are refused with HTTP 403. curl and scripts send none of these;
  a URL typed into the browser's address bar still works.
- **Files only in allowed folders:** every file argument (`path`, `dir`, `file`, `faces`, `ref`, `out`, `before`, `after`, `pose`,
  `poses`, `along`, `boxes`, `expected`, and file names inside arguments such as `poses=` lists or `@file` in `rays`)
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
