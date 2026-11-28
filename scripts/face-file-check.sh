#!/usr/bin/env bash
# FEAT-310: checks SkyLink's face file tools on real face files without the game. Read-only on the game's folders: files are read
# where they are, vanilla meshes are extracted into a temporary folder.
#
#   scripts/face-file-check.sh [FACE.nif ...]
#
# With no arguments: the SkyLinkAI.esp face files (larger than a stand-in) in the Steam Data folder and MO2's overwrite. Each file is
# read and written back (must be byte for byte), written again with only the blocks in use, and checked. Then the hair of the first
# file is swapped for a vanilla hair (with its hairline) and swapped back, as SetHeadPart does on a slot character.
# SKYRIM_DATA and MO2_OVERWRITE override the folders. Exit code 1 when a check fails.
set -euo pipefail
repo="$(cd "$(dirname "$0")/.." && pwd)"
data="${SKYRIM_DATA:-/mnt/l/SteamLibrary/steamapps/common/Skyrim Special Edition/Data}"
overwrite="${MO2_OVERWRITE:-/mnt/c/Users/cory/AppData/Local/ModOrganizer/Skyrim Special Edition/overwrite}"

if [[ ! -f "$repo/SkyrimMCP/SkyrimMCP.snk" ]]; then
    echo "SkyrimMCP/SkyrimMCP.snk is missing (git-ignored): copy it from the main checkout first." >&2
    exit 2
fi
dotnet build "$repo/SkyrimMCP/SkyrimMCP.csproj" -c Debug -nologo -v q >/dev/null
dll="$(find "$repo/SkyrimMCP/bin/Debug" -name SkyrimMCP.dll | head -1)"

files=("$@")
if [[ ${#files[@]} -eq 0 ]]; then
    for root in "$data" "$overwrite"; do
        dir="$root/meshes/actors/character/facegendata/facegeom/SkyLinkAI.esp"
        [[ -d "$dir" ]] || continue
        while IFS= read -r f; do files+=("$f"); done < <(find "$dir" -maxdepth 1 -iname '*.nif' -size +2k | sort)
    done
fi
if [[ ${#files[@]} -eq 0 ]]; then echo "No face files found (give some as arguments)." >&2; exit 2; fi

status=0
first=""
for f in "${files[@]}"; do
    if out="$(dotnet "$dll" --face-check "$f")"; then result=passed; else result=FAILED; status=1; fi
    summary="$(printf '%s' "$out" | python3 -c 'import json,sys; d=json.load(sys.stdin); c=d.get("compact",{}); print(d.get("roundTrip"), "| compact:", c.get("same"), "| problems:", len(d.get("problems") or []) + len(c.get("problems") or []), d.get("error") or "")')"
    echo "$result  $(basename "$f")  $summary"
    # The swaps below start from a face with plain hair (no physics parts yet).
    if [[ -z "$first" ]] && ! printf '%s' "$out" | grep -q 'Virtual\|KSSMP'; then first="$f"; fi
done
first="${first:-${files[0]}}"

# A hair swap and back on the first such file, with vanilla meshes.
meshes="$(mktemp -d)"
trap 'rm -rf "$meshes"' EXIT
bsa="$data/Skyrim - Meshes0.bsa"
if [[ -f "$bsa" ]]; then
    python3 -I "$repo/scripts/bsa-extract.py" "$bsa" --extract 'character assets\\(hair\\(male|female)\\(hair01|hairline01)\.nif|(male|female)head\.nif)' "$meshes" >/dev/null
    shapes="$(dotnet "$dll" --face-check "$first" | python3 -c 'import json,sys; print(" ".join(json.load(sys.stdin)["shapes"]))')"
    sex=Male; [[ "$shapes" == *Female* ]] && sex=Female
    hair="$(printf '%s\n' $shapes | grep -i 'hair' | grep -vi 'line\|hl$' | head -1 || true)"
    line="$(printf '%s\n' $shapes | grep -i 'hairline\|hl$' | head -1 || true)"
    if [[ -n "$hair" ]]; then
        m='Actors\Character\Character Assets'
        args=(--meshes "$meshes" --face-model "$m\\${sex}Head.nif" --out "$meshes/swapped.nif"
              --swap "$hair" "SkyLinkCheckHair" "$m\\Hair\\$sex\\Hair01.nif" hair --extra SkyLinkCheckHairLine "$m\\Hair\\$sex\\HairLine01.nif")
        [[ -n "$line" ]] && args+=(--remove "$line")
        if out="$(dotnet "$dll" --face-check "$first" "${args[@]}")"; then result=passed; else result=FAILED; status=1; fi
        echo "$result  hair swap on $(basename "$first"): $(printf '%s' "$out" | python3 -c 'import json,sys; d=json.load(sys.stdin); s=d.get("swap") or {}; print(s.get("Removed"), "->", s.get("Added"), s.get("Fit"), d.get("error") or "")')"
        if [[ -f "$meshes/swapped.nif" ]]; then
            if out="$(dotnet "$dll" --face-check "$meshes/swapped.nif" --meshes "$meshes" --face-model "$m\\${sex}Head.nif" \
                    --swap SkyLinkCheckHair SkyLinkCheckHair2 "$m\\Hair\\$sex\\Hair01.nif" hair --remove SkyLinkCheckHairLine)"; then result=passed; else result=FAILED; status=1; fi
            echo "$result  and back again: $(printf '%s' "$out" | python3 -c 'import json,sys; d=json.load(sys.stdin); s=d.get("swap") or {}; print(s.get("shapes"), d.get("error") or "")')"
        fi
    else
        echo "skipped  hair swap: $(basename "$first") has no hair shape"
    fi
else
    echo "skipped  hair swap: $bsa not found"
fi

# SMP-310: KS Hairdos SMP Veneris (physics chain, VirtualHead/VirtualGround physics shapes, and a collision part whose record names
# VirtualHairCollision_2_1.nif, which KS doesn't ship) put on the first file, then the same part copied again (the repair SetHeadPart
# does when asked for a part the character has). Checked against the meshes: bones in the mesh's chain under the head, physics shapes
# with their own vertices, the stand-in collapsed to one point.
ks="KS Hairdo's\\HDT"
if [[ -f "$data/meshes/KS Hairdo's/HDT/Veneris.nif" ]]; then
    smp=(--meshes "$data" --swap SkyLinkNoHair KSSMP_Veneris "$ks\\Veneris.nif" hair --extra KSSMP_Veneris_HL "$ks\\VenerisHL.nif"
         --extra VirtualHead "$ks\\VirtualHead.nif" --extra VirtualGround "$ks\\VirtualGround.nif"
         --extra VirtualHairCollision_2 "$ks\\VirtualHairCollision_2_1.nif")
    report='import json,sys; d=json.load(sys.stdin); s=d.get("swap") or {}; print(s.get("physics"), s.get("problems"), d.get("error") or "")'
    if out="$(dotnet "$dll" --face-check "$first" --out "$meshes/smp.nif" "${smp[@]}")"; then result=passed; else result=FAILED; status=1; fi
    echo "$result  SMP hair on $(basename "$first"): $(printf '%s' "$out" | python3 -c "$report")"
    if [[ -f "$meshes/smp.nif" ]]; then
        smp[3]=KSSMP_Veneris
        if out="$(dotnet "$dll" --face-check "$meshes/smp.nif" --recopy "${smp[@]}")"; then result=passed; else result=FAILED; status=1; fi
        echo "$result  SMP hair copied again: $(printf '%s' "$out" | python3 -c "$report")"
    fi
else
    echo "skipped  SMP swap: KS Hairdos SMP's Veneris.nif isn't installed loose"
fi
exit $status
