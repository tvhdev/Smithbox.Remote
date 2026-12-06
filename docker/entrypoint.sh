#!/bin/sh
# Starts Xvfb directly (xvfb-run hangs in the container), then Smithbox. Arguments go to Smithbox (e.g. --remote-role Docker).
# Smithbox main since 2026-11-30 keeps settings and projects in Smithbox/v3, copied from Smithbox/ on its first start;
# 3.0.0 and older use Smithbox/ itself. Written to Smithbox/, and to v3 as well once it exists.
setup() {
SB="$1"
CFG="$SB/Configuration/Configuration.json"
if [ ! -f "$CFG" ]; then
    # SDL reports no usable DPI under Xvfb, which would give a font size of 0
    mkdir -p "$(dirname "$CFG")"
    echo '{"Interface_Scale_by_DPI": false}' > "$CFG"
fi

# SMITHBOX_PROJECT_TYPE set: write a project for /project + /game unless one with this GUID exists
if [ -n "$SMITHBOX_PROJECT_TYPE" ]; then
    case "$SMITHBOX_PROJECT_TYPE" in
        DES) T=1 ;; DS1) T=2 ;; DS1R) T=3 ;; DS2S) T=4 ;; DS3) T=5 ;; BB) T=6 ;; SDT) T=7 ;; ER) T=8 ;; AC6) T=9 ;; DS2) T=10 ;; NR) T=15 ;;
        *[!0-9]*) echo "SMITHBOX_PROJECT_TYPE: unknown game '$SMITHBOX_PROJECT_TYPE' (DES DS1 DS1R DS2 DS2S DS3 BB SDT ER AC6 NR or the number from ProjectType.cs)" >&2; exit 2 ;;
        *) T=$SMITHBOX_PROJECT_TYPE ;;
    esac
    GUID=00000000-0000-4000-8000-000000000001
    P="$SB/Projects/$GUID.json"
    if [ ! -f "$P" ]; then
        mkdir -p "$SB/Projects"
        cat > "$P" <<JSON
{
  "ProjectGUID": "$GUID",
  "ProjectName": "${SMITHBOX_PROJECT_NAME:-project}",
  "ProjectPath": "/project",
  "DataPath": "/game",
  "ProjectType": $T,
  "AutoSelect": true,
  "EnableMapEditor": true,
  "EnableParamEditor": true
}
JSON
        echo "entrypoint: wrote project $P (type $T)"
    fi
fi

}
setup "$HOME/.local/share/Smithbox"
[ -d "$HOME/.local/share/Smithbox/v3" ] && setup "$HOME/.local/share/Smithbox/v3"

# a stopped container keeps the display lock; without this Xvfb does not start after docker restart
rm -f /tmp/.X99-lock /tmp/.X11-unix/X99
Xvfb :99 -screen 0 1920x1080x24 -dpi 96 -nolisten tcp 2>/dev/null &
sleep 2
exec ./Smithbox.Vulkan "$@"
