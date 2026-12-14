#!/usr/bin/env bash
# MRQ_6_snapshot.sh <outdir> <locationId>
# Stage 6 "before / after" snapshot of the reports, dashboards and lists that multi-room bookings touch.
# Saves each GET once for everything (<name>_all.json) and once for one location (<name>_loc.json),
# as `jq -S` output with the keys that change between two runs removed. Run it into snap_before now,
# into snap_after once MRQ_61.. and the API are published, then: diff -r snap_before snap_after
# Pick <locationId> = a location WITHOUT multi-room bookings (MRQ_60 grid 3): its files must be byte-identical.
#
# Environment:
#   WN_API    API base URL (default http://localhost:5000)
#   WN_TOKEN  super-admin bearer token (copy it from the CMS local storage). If unset you are asked for it (input hidden).
#   WN_STRIP  extra comma-separated JSON key names to remove (timestamps), added to the built-in list below.
# The token is never written to disk or printed.
set -euo pipefail

if [ $# -ne 2 ]; then echo "usage: $0 <outdir> <locationId>" >&2; exit 2; fi
OUT="$1"; LOC="$2"
case "$LOC" in ''|*[!0-9]*) echo "locationId must be a number" >&2; exit 2;; esac
command -v jq >/dev/null || { echo "jq is required" >&2; exit 2; }
command -v curl >/dev/null || { echo "curl is required" >&2; exit 2; }
API="${WN_API:-http://localhost:5000}"; API="${API%/}"
if [ -z "${WN_TOKEN:-}" ]; then
  read -r -s -p "WN_TOKEN (super-admin bearer token): " WN_TOKEN; echo
fi
[ -n "$WN_TOKEN" ] || { echo "no token" >&2; exit 2; }
mkdir -p "$OUT"

# Keys that change between two runs a minute apart (timestamps). Extend with WN_STRIP if diff -r shows more.
STRIP='generatedAt,GeneratedAt,asOf,AsOf,generatedOn,serverTime,fetchedAt,timestamp,now'
[ -n "${WN_STRIP:-}" ] && STRIP="$STRIP,$WN_STRIP"
JQ_DEL="walk(if type == \"object\" then del(.${STRIP//,/, .}) else . end)"

fail=0
# snap <name> <path> <extra query for the location variant>
# <extra> is appended to the _loc call only (the _all call has none). Endpoints with no location
# parameter pass an empty extra, so their _loc file is the same call (listed for completeness).
snap() {
  local name="$1" path="$2" extra="$3" variant url sep file
  for variant in all loc; do
    url="$API/$path"
    if [ "$variant" = loc ] && [ -n "$extra" ]; then
      case "$path" in *\?*) sep='&';; *) sep='?';; esac
      url="$url$sep${extra//@LOC@/$LOC}"
    fi
    file="$OUT/${name}_${variant}.json"
    if curl -fsS --max-time 120 -H "Authorization: Bearer $WN_TOKEN" -H 'Accept: application/json' "$url" \
         | jq -S "$JQ_DEL" > "$file.tmp"; then
      mv "$file.tmp" "$file"; echo "ok    $file"
    else
      rm -f "$file.tmp"; echo "FAIL  $variant $path" >&2; fail=1
    fi
  done
}

snap ceo_dashboard           'api/ceo/dashboard'                            'locationId=@LOC@'
snap ceo_rooms               'api/ceo/rooms'                                'locationId=@LOC@'
snap ceo_seats               'api/ceo/seats'                                'locationId=@LOC@'
snap ceo_discounts           'api/ceo/discounts'                            'locationId=@LOC@'
snap ceo_breakdown_occupancy 'api/ceo/breakdown?metric=occupancy-type'      'locationId=@LOC@'
snap sales_dashboard         'api/sales-manager/dashboard'                  'locationId=@LOC@'
snap dash_overview           'api/dashboard/overview'                       'locationId=@LOC@'
snap dash_main_summary       'api/dashboard/main-summary'                   'locationId=@LOC@'
snap dash_inventory          'api/dashboard/inventory?pageSize=200'         'locationIds=@LOC@'
snap dash_occupied_spaces    'api/dashboard/occupied-spaces'                'locationId=@LOC@'
snap dash_forecast           'api/dashboard/forecast'                       'locationId=@LOC@'
snap dash_role               'api/dashboard/role'                           'locationId=@LOC@'
snap space_list              'api/space?limit=1000'                         ''
snap space_availability      'api/space/availability-counts'                ''
snap space_config            'api/space-config'                             ''
snap booking_list            'api/booking?limit=200'                        'locationId=@LOC@'

if [ "$fail" -ne 0 ]; then echo "some calls failed (see FAIL above)" >&2; exit 1; fi
echo "done: $(ls "$OUT"/*.json | wc -l | tr -d ' ') files in $OUT"
