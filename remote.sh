#!/usr/bin/env bash
# Client for the remote control: remote.sh <command> [key=value ...]
#   remote.sh help                      all commands with their arguments
#   remote.sh camera pos=130,-18,160 lookat=130,-19,176 fov=40
#   remote.sh leak-scan points=@points.json      key=@file: the value is read from the file
#   remote.sh screenshot path=shots/a.png        relative paths are taken from the current folder
# Target: SMITHBOX_REMOTE_PORT (default 7780) on 127.0.0.1, or SMITHBOX_DOCKER=<container> to run curl inside that
# container (the server listens on 127.0.0.1:7790 there). SMITHBOX_REMOTE_TOKEN is sent as the X-Smithbox-Token header.
# Paths (path, dir, file, faces, ref, out, before, after, projectPath, dataPath) are absolute paths as Smithbox sees them:
#   - SMITHBOX_DOCKER: a path under a bind mount of the container is translated to the container path (and back in the answer);
#     other paths are passed on unchanged.
#   - SMITHBOX_REMOTE_WSL=1: Smithbox runs on Windows and this script in WSL; uses curl.exe and turns Linux paths into Windows paths
#     (wslpath -w), e.g. /home/me/shots/a.png -> \\wsl.localhost\<distro>\home\me\shots\a.png.
# Exit code 1 when the answer does not contain "ok":true (the answer is printed anyway).
set -euo pipefail
cmd=${1:?"usage: remote.sh <command> [key=value ...]"}
shift

wsl=${SMITHBOX_REMOTE_WSL:-0}
mounts=()
if [[ -n "${SMITHBOX_DOCKER:-}" ]]; then
    # host=container pairs: SMITHBOX_DOCKER_MOUNTS, else SMITHBOX_HOST_MOUNTS in the container (set by docker/compose.yaml; relative
    # host paths are relative to the compose folder), else the container's bind mounts (Docker Desktop shows internal paths there)
    m=${SMITHBOX_DOCKER_MOUNTS:-}
    if [[ -z "$m" ]]; then
        m=$(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$SMITHBOX_DOCKER" 2>/dev/null | sed -n 's/^SMITHBOX_HOST_MOUNTS=//p' || true)
        if [[ -n "$m" ]]; then
            wd=$(docker inspect -f '{{index .Config.Labels "com.docker.compose.project.working_dir"}}' "$SMITHBOX_DOCKER" 2>/dev/null || true)
            IFS=',' read -ra pairs <<< "$m"; m=""
            for pr in "${pairs[@]}"; do
                [[ -z "$pr" ]] && continue
                h=${pr%%=*}; [[ "$h" != /* && -n "$wd" ]] && h=$(realpath -m "$wd/$h")
                m+="$h=${pr#*=},"
            done
        else
            m=$(docker inspect -f '{{range .Mounts}}{{.Source}}={{.Destination}},{{end}}' "$SMITHBOX_DOCKER" 2>/dev/null || true)
        fi
    fi
    IFS=',' read -ra mounts <<< "$m"
fi

# host path -> container path (longest matching bind mount); unchanged when no mount matches
to_container() {
    local val=$1 best="" bestc="" m h c
    for m in "${mounts[@]}"; do
        [[ -z "$m" ]] && continue
        h=${m%%=*}; c=${m#*=}
        if [[ ( "$val" == "$h"/* || "$val" == "$h" ) && ${#h} -gt ${#best} ]]; then best=$h; bestc=$c; fi
    done
    if [[ -n "$best" ]]; then echo "$bestc${val#"$best"}"; else echo "$val"; fi
}

path_keys='^(path|dir|file|faces|ref|out|before|after|pose|projectPath|dataPath)$'
args=()
for kv in "$@"; do
    key=${kv%%=*}; val=${kv#*=}
    if [[ "$val" == @* && ! "$key" =~ $path_keys ]]; then
        f=${val#@}; [[ "$f" != /* ]] && f=$PWD/$f
        [[ -f "$f" ]] || { echo "remote.sh: file $f is missing ($key=@...)" >&2; exit 2; }
        val=$(cat "$f")
    fi
    # dir is a direction vector (x,y,z) for camera/ray/place-on, a folder otherwise
    if [[ "$key" =~ $path_keys && ! ( "$key" == dir && "$val" =~ ^[-+0-9.eE]+(,[-+0-9.eE]+)*$ ) && -n "$val" ]]; then
        # a Windows path (C:\...) or UNC path is passed on as it is
        if [[ ! "$val" =~ ^([A-Za-z]:|\\\\) ]]; then
            [[ "$val" == /* ]] || val=$PWD/$val
            if [[ -n "${SMITHBOX_DOCKER:-}" ]]; then
                c=$(to_container "$val")
                [[ "$c" == "$val" && ${#mounts[@]} -gt 0 ]] && echo "remote.sh: $key=$val is under no mount of $SMITHBOX_DOCKER (stays inside the container)" >&2
                val=$c
            elif [[ "$wsl" == 1 ]]; then val=$(wslpath -w "$val"); fi
        fi
    fi
    args+=(--data-urlencode "$key=$val")
done
if [[ -n "${SMITHBOX_REMOTE_TOKEN:-}" ]]; then args+=(-H "X-Smithbox-Token: $SMITHBOX_REMOTE_TOKEN"); fi

if [[ -n "${SMITHBOX_DOCKER:-}" ]]; then
    out=$(docker exec "$SMITHBOX_DOCKER" curl -s -G --max-time 3600 "${args[@]}" "http://127.0.0.1:7790/$cmd") || {
        echo "{\"ok\":false,\"error\":\"container $SMITHBOX_DOCKER not reachable (docker ps)\"}"; exit 1; }
    # container paths in the answer back to host paths (needs jq; without it the answer is printed as received)
    if [[ ${#mounts[@]} -gt 0 ]] && command -v jq >/dev/null; then
        jqmap='.'
        for m in "${mounts[@]}"; do
            [[ -z "$m" ]] && continue
            c=${m#*=}
            jqmap+=" | walk(if type == \"string\" and startswith(\"$c/\") then \"${m%%=*}\" + .[${#c}:] else . end)"
        done
        out=$(printf '%s' "$out" | jq -c "$jqmap" 2>/dev/null || printf '%s' "$out")
    fi
else
    curl_bin=curl; [[ "$wsl" == 1 ]] && curl_bin=curl.exe
    out=$("$curl_bin" -s -G --max-time 3600 "${args[@]}" "http://127.0.0.1:${SMITHBOX_REMOTE_PORT:-7780}/$cmd") || {
        echo "{\"ok\":false,\"error\":\"Smithbox not reachable on port ${SMITHBOX_REMOTE_PORT:-7780} (started with --remote-port?)\"}"; exit 1; }
fi
printf '%s\n' "$out"
printf '%s' "$out" | grep -Eq '"ok": ?true'
