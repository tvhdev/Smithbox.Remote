# Smithbox.Remote in Docker

Smithbox with the remote control in a Linux container, CPU rendering (Mesa llvmpipe) under Xvfb. No GPU and no window needed.
Smithbox is built from GitHub at the ref in `../SMITHBOX_REF`.

## Start

```
cd docker
cp .env.example .env          # set GAME_DATA, PROJECT_DIR, PROJECT_TYPE
mkdir -p out                  # OUTPUT_DIR, must exist and belong to SMITHBOX_UID
docker compose up -d --build  # the first build takes several minutes
export SMITHBOX_DOCKER=smithbox
until ../remote.sh wait; do sleep 2; done   # the server needs a few seconds after the container starts
../remote.sh status
```

| `.env` | Meaning |
| --- | --- |
| `GAME_DATA` | Unpacked game data, mounted read-only at `/game` |
| `PROJECT_DIR` | Mod project folder, mounted at `/project` |
| `OUTPUT_DIR` | Screenshots and other output, mounted at `/out` (the only extra folder the remote control may write to) |
| `PROJECT_TYPE` | `DES DS1 DS1R DS2 DS2S DS3 BB SDT ER AC6 NR` or the number from Smithbox's `ProjectType.cs` |
| `PROJECT_NAME`, `CONTAINER_NAME` | Labels; the container name is also the compose project name and the window title role |
| `IMAGE` | Image name to build and run (default `smithbox-remote`) |
| `SMITHBOX_UID`, `SMITHBOX_GID` | Owner of the files Smithbox writes (`id -u`, `id -g`) |

With `PROJECT_TYPE` set, the container writes a Smithbox project for `/project` and `/game` on first start (Map Editor and
Param Editor on). It lives in the volume `smithbox-home` together with Smithbox's settings; to change the game or start over,
`docker compose down -v`. Leave `PROJECT_TYPE` empty to put your own project JSON into that volume
(`.local/share/Smithbox/Projects/<GUID>.json`, and `Smithbox/v3/...` for Smithbox main after 2026-11-30; see the main README).

## Calling it

The server listens on `127.0.0.1:7790` inside the container only. `../remote.sh` with `SMITHBOX_DOCKER=<container>` runs the
requests through `docker exec` and maps host paths under the mounts to container paths and back (it reads the host paths from
`SMITHBOX_HOST_MOUNTS`, which the compose file sets, because Docker Desktop does not report them). A path outside the mounts
stays inside the container; `remote.sh` warns about it.

```
../remote.sh map-load map=m10_00_00_00
../remote.sh screenshot path=out/a.png settle=3
```

Without the script: `docker exec smithbox curl -s -G http://127.0.0.1:7790/status`.

## Notes

- Several instances: one env file per instance with its own `CONTAINER_NAME`, started with
  `docker compose --env-file <name>.env up -d` (each gets its own compose project and home volume).
- `docker restart` and `restart: unless-stopped` work; the project and settings stay in the home volume.
- Log: `docker logs smithbox` (lines with ` remote ` show each command and its result).
- Speed per view (camera + screenshot): 7-10 s at 1600x900 with `settle=10`, about 2.3 s with `settle=3` and
  `window width=960 height=540`.
- Windows build of Smithbox with the extension instead of the image: `docker build -f docker/Dockerfile --target win -o out/win-x64 .`
  from the repository root.
