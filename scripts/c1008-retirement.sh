# CARD-1609 receipt coordinator. Sourced by c590-remote.sh. ASCII only.
# A Ready receipt is review material plus the host record apply consumes.
# proof.md is rendered from the audit rows and is never parsed to authorize a delete.

# Host freshness fence: from the question to origin, the exchange, custody
# writes and each effect must fit this many monotonic milliseconds. The binding
# reread and its clock check run before that question and do not consume this
# window. An expired successful observation can be replaced once per gate
# (CARD-2927). PROVISIONAL
# (operator decision 2026-11-16, CARD-1955): the native one-repository control
# measured 5,070 and 5,050 ms against the former 5,000 ms; twice the worst sample,
# rounded up, is 11,000 ms. The desktop control/Git budget, the 10-second
# response read and the 900-second proof lifetime are independent. Revisit: if a
# measured exchange exceeds 8 s, or after the first 5 native applies, re-measure
# and tighten. See docs/investigations/2026-11-16-retire-temp-fence-11s.md.
C1609_EFFECT_WINDOW_MS=11000

c1609_retirement_root() {
    printf '%s/retirement/%s' "$SERVER2_ROOT" "$C1008_OPERATION"
}

c1609_note_census_attempt() {
    local attempt="$1" delay="$2" started="$3" finished="$4"
    mkdir -p -- "$CASE_DIR" || return 1
    (umask 077; jq -cn --argjson attempt "$attempt" --argjson delay "$delay" \
        --argjson started "$started" --argjson finished "$finished" \
        --arg gate "$gate_id" --arg cause "${C1008_TASK_ERROR:-}" \
        '{gateId:$gate,attempt:$attempt,backoffSeconds:$delay,cause:$cause,
          startedMonotonicMs:$started,finishedMonotonicMs:$finished,elapsedMs:($finished-$started)}' \
        >> "$CASE_DIR/c1609-census.jsonl") || return 1
    sync -- "$CASE_DIR/c1609-census.jsonl"
}

c1609_monotonic_ms() {
    local uptime ignored
    read -r uptime ignored < /proc/uptime || return 1
    [[ "$uptime" =~ ^([0-9]+)\.([0-9]{2})$ ]] || return 1
    printf '%s\n' "$((10#${BASH_REMATCH[1]} * 1000 + 10#${BASH_REMATCH[2]} * 10))"
}

# Four attempts. Backoff after attempts 1, 2 and 3 is 2s, 5s, 10s.
# Only Drift and Unstable are retried. A bound land or a malformed census returns immediately.
# Containers-already-removed does not forgive Drift on this path.
c1609_census_v2_loop() {
    local attempt=1 code delay started finished now gate_id
    local C1609_CENSUS_DEADLINE_MS
    started="$(c1609_monotonic_ms)" || return 2
    C1609_CENSUS_DEADLINE_MS=$((started + 180000))
    gate_id="${BASHPID}-${started}-${RANDOM}"
    while [ "$attempt" -le 4 ]; do
        now="$(c1609_monotonic_ms)" || return 2
        if [ "$now" -ge "$C1609_CENSUS_DEADLINE_MS" ]; then
            C1008_TASK_ERROR='RecycleTaskCensusUnknown cause=Deadline'
            return 2
        fi
        started="$now"
        code=0
        c1008_tasks_collect_attempt || code=$?
        finished="$(c1609_monotonic_ms)" || return 2
        delay=0
        if [ "$finished" -ge "$C1609_CENSUS_DEADLINE_MS" ]; then
            C1008_TASK_ERROR='RecycleTaskCensusUnknown cause=Deadline'; code=2
        fi
        case "${C1008_TASK_ERROR:-}" in
            "RecycleTaskCensusUnknown cause=Drift "*|"RecycleTaskCensusUnknown cause=Unstable")
                if [ "$code" != 0 ] && [ "$attempt" -lt 4 ]; then
                    case "$attempt" in 1) delay=2 ;; 2) delay=5 ;; 3) delay=10 ;; esac
                fi
                ;;
        esac
        if [ "$delay" != 0 ] && [ "$((finished + delay * 1000))" -ge "$C1609_CENSUS_DEADLINE_MS" ]; then
            C1008_TASK_ERROR='RecycleTaskCensusUnknown cause=Deadline'; code=2; delay=0
        fi
        c1609_note_census_attempt "$attempt" "$delay" "$started" "$finished" || {
            C1008_TASK_ERROR='RecycleTaskCensusUnknown cause=ReceiptUnavailable'; return 2;
        }
        now="$(c1609_monotonic_ms)" || return 2
        if [ "$now" -ge "$C1609_CENSUS_DEADLINE_MS" ]; then
            C1008_TASK_ERROR='RecycleTaskCensusUnknown cause=Deadline'; return 2
        fi
        [ "$code" != 0 ] || return 0
        [ "$delay" != 0 ] || return "$code"
        sleep "$delay" || return 2
        attempt=$((attempt + 1))
    done
    return 2
}

# Current runtime is protected host configuration, never a creating SHA or a
# cleanup receipt. Resolve a mutable reference once per phase; helpers receive
# only the resulting installed digest. The explicit Docker --user remains 1654.
c1609_resolve_current_audit() {
    local file="$SERVER2_ROOT/audit-current.json" canonical ref image
    c1609_custody "$file" file || return 1
    [ "$(stat -c %s -- "$file")" -le 8192 ] || return 1
    canonical="$(jq -cS -s 'if length==1 then .[0] else error("runtime") end' "$file" 2>/dev/null)" || return 1
    [ "$(cat -- "$file")" = "$canonical" ] || return 1
    jq -e 'type=="object" and keys==["image","policyVersion","protocol","schema"] and
        .schema==1 and .protocol==2 and .policyVersion==1 and (.image|type)=="string" and
        (.image|length)<=256 and (.image|test("^[A-Za-z0-9][A-Za-z0-9._/:@-]*$"))' "$file" >/dev/null 2>&1 || return 1
    ref="$(jq -r .image "$file")" || return 1
    image="$(docker image inspect -f '{{.Id}}' "$ref" 2>/dev/null)" || return 1
    [[ "$image" =~ ^sha256:[0-9a-f]{64}$ ]] || return 1
    if [[ "$ref" == sha256:* ]]; then [ "$ref" = "$image" ] || return 1; fi
    printf '%s\n' "$image"
}

# Deployment installs current tooling after the image build. This is installation
# provenance, not a requirement to recover that build when retiring old content.
c1609_publish_current_audit() {
    local ref="$1" image
    c1609_custody "$SERVER2_ROOT" dir || return 1
    image="$(docker image inspect -f '{{.Id}}' "$ref" 2>/dev/null)" || return 1
    [[ "$image" =~ ^sha256:[0-9a-f]{64}$ ]] || return 1
    jq -ncS --arg image "$image" '{schema:1,protocol:2,policyVersion:1,image:$image}' |
        c1609_persist "$SERVER2_ROOT/audit-current.json"
}

# Only local safety facts enter the preview/apply inventory comparison. A new
# advertised remote tip can prove the same retained objects without changing it.
c1609_inventory_digest() {
    local file="$1"
    [ -f "$file" ] && [ ! -L "$file" ] || return 1
    LC_ALL=C awk '/^(entry repo=|tip=|inventory-local-|repositories=|disposable-fixture|published-fetch-head)/' "$file" |
        LC_ALL=C sort | sha256sum | cut -d' ' -f1
}

c1609_copy_preview_rows() {
    local root="$1" line
    : > "$root/findings.jsonl"
    if [ -f "$CASE_DIR/preview-audit.out" ] && [ ! -L "$CASE_DIR/preview-audit.out" ]; then
        cp -f -- "$CASE_DIR/preview-audit.out" "$root/audit.txt" || return 1
        while IFS= read -r line; do
            case "$line" in
                *'"kind":'*) printf '%s\n' "$line" >> "$root/findings.jsonl" ;;
            esac
        done < "$CASE_DIR/preview-audit.out"
    fi
    printf '%s\n' \
        "CARD-1609 volume retirement preview" \
        "operation: $C1008_OPERATION" \
        "project: $C1008_PROJECT" \
        "state: ${2:-unknown}" \
        "Machine rows: findings.jsonl and audit.txt (path, kind, commit)." \
        "This file is a rendering of those rows. It is not parsed to authorize deletion." \
        > "$root/proof.md"
}

# Custody is checked on every open and on every ancestor. A sticky root-owned
# temporary directory is allowed only above the private operation boundary.
c1609_custody() {
    local path="$1" kind="$2" uid mode links here facts
    local -a parents=()
    [[ "$path" == /* ]] || return 1
    [ ! -L "$path" ] || return 1
    if [ "$kind" = file ]; then
        [ -f "$path" ] || return 1
        read -r uid mode links < <(stat -c '%u %a %h' -- "$path") || return 1
        [ "$uid" = "$EUID" ] && [ "$links" = 1 ] && (( (8#$mode & 022) == 0 )) || return 1
        case "$path" in
            */*) here="${path%/*}"; [ -n "$here" ] || here=/ ;;
            *) here=. ;;
        esac
    else
        here="$path"
    fi
    while :; do
        [ -d "$here" ] && [ ! -L "$here" ] || return 1
        parents+=("$here")
        [ "$here" != / ] || break
        here="${here%/*}"; [ -n "$here" ] || here=/
    done
    # One stat per chain. Keep the pathname checks and require every result.
    facts="$(stat -c '%u %a' -- "${parents[@]}")" || return 1
    for here in "${parents[@]}"; do
        read -r uid mode || return 1
        [ "$uid" = "$EUID" ] || [ "$uid" = 0 ] || return 1
        if (( (8#$mode & 022) != 0 )); then
            # Sticky /tmp is outside the protected root; a writable operation or
            # retirement ancestor is never accepted on the strength of sticky.
            [ "$uid" = 0 ] && (( (8#$mode & 01000) != 0 )) &&
                [[ "$SERVER2_ROOT/" == "$here/"* ]] && [ "$here" != "$SERVER2_ROOT" ] || return 1
        fi
    done <<< "$facts"
}

# stdin -> one canonical private file. Both file and directory data must reach
# the filesystem before a Ready/intent acknowledgement. No partial file is read.
c1609_persist() {
    local file="$1" dir tmp
    dir="$(dirname -- "$file")"
    c1609_custody "$dir" dir || return 1
    if [ -e "$file" ] || [ -L "$file" ]; then c1609_custody "$file" file || return 1; fi
    tmp="$(umask 077; mktemp "$dir/record.XXXXXXXX")" || return 1
    # GNU sync with file operands fsyncs those objects. -f would syncfs the
    # containing filesystem, unnecessarily coupling each intent to unrelated IO.
    if ! jq -cS . > "$tmp" || ! sync -- "$tmp" || ! mv -T -- "$tmp" "$file" || ! sync -- "$dir"; then
        [ ! -e "$tmp" ] || rm -f -- "$tmp"
        return 1
    fi
}

c1609_target_snapshot() {
    local name facts mount identity raw labels_digest result='{}'
    local -a names=("${C1008_TARGETS[@]}")
    if [ "$#" = 1 ]; then names=("$1"); fi
    for name in "${names[@]}"; do
        case "$name" in
            "${C1008_PROJECT}_work"|"${C1008_PROJECT}_runner-tmp"|"${C1008_PROJECT}_runner-state"|"${C1008_PROJECT}_dind-data") ;;
            *) return 1 ;;
        esac
        facts="$(c1008_volume "$name")" || return 1
        if [ "$facts" != null ]; then
            raw="$(docker volume inspect "$name")" || return 1
            labels_digest="$(printf '%s' "$raw" | jq -ceS --arg name "$name" '
                if length!=1 or .[0].Name!=$name or (.[0].Labels|type)!="object" then error("identity")
                else .[0].Labels end' | sha256sum | cut -d' ' -f1)" || return 1
            facts="$(printf '%s' "$facts" | jq -ce --arg name "$name" '
                if .Name!=$name or .Driver!="local" or (.CreatedAt|type)!="string" or .CreatedAt=="" or
                   (.Mountpoint|type)!="string" or (.Labels|type)!="object" then error("identity")
                else {Name,Driver,Options,CreatedAt,Mountpoint,Scope:(.Scope // "local"),
                    Labels:(.Labels|with_entries(select(.key=="com.docker.compose.project" or
                      .key=="com.docker.compose.volume")))} end')" || return 1
            mount="$(printf '%s' "$facts" | jq -r .Mountpoint)"
            [ "$(sudo -n readlink -e -- "$mount")" = "$mount" ] && [ ! -L "$mount" ] || return 1
            identity="$(sudo -n stat -c '%d:%i:%z' -- "$mount")" || return 1
            [[ "$identity" =~ ^[0-9]+:[0-9]+:[0-9]{4}- ]] && [[ "$identity" != *[$'\n\r\t']* ]] || return 1
            facts="$(printf '%s' "$facts" | jq -c --arg stat "$identity" --arg role "${name#"${C1008_PROJECT}_"}" \
                --arg labels "$labels_digest" '. + {hostStat:$stat,role:$role,allLabelsDigest:$labels}')" || return 1
        fi
        result="$(printf '%s' "$result" | jq -c --arg name "$name" --argjson facts "$facts" '.[$name]=$facts')" || return 1
    done
    printf '%s' "$result" | jq -cS .
}

# Trusted control-host configuration, never an audited volume's origin list.
# C1609_ORIGINS_REASON names the failed registry check (CARD-1689).
c1609_export_trusted_origins() {
    local requests="$1" destination="$2" registry="$SERVER2_ROOT/retirement-origins.json" mode="${3:-durable}" body result
    C1609_ORIGINS_REASON=''
    case "$mode" in durable|memory) ;; *) C1609_ORIGINS_REASON=registry-invalid; return 1 ;; esac
    [ -s "$requests" ] || return 0
    if [ ! -e "$registry" ] && [ ! -L "$registry" ]; then C1609_ORIGINS_REASON=registry-missing; return 1; fi
    C1609_ORIGINS_REASON=registry-invalid
    body="$(c1609_read_canonical "$registry")" || return 1
    C1609_ORIGINS_REASON=unapproved-origin
    result="$(printf '%s\n' "$body" | jq -cS --arg project "$C1008_PROJECT_ID" --rawfile requests "$requests" '
      . as $registry |
      if (try (
        keys==["projects","schema"] and .schema==1 and (.projects|type)=="object" and
        all(.projects|to_entries[]; (.key|test("^[0-9a-f-]{36}$")) and
          (.value|keys)==["origins"] and (.value.origins|type)=="array" and
          (.value.origins|length)==(.value.origins|unique|length) and
          all(.value.origins[];type=="string" and length>0))
      ) catch false)|not then "registry-invalid"
      elif $registry.projects[$project]==null then "registry-project"
      elif ($requests|split("\n")|map(select(length>0))|all(.[];
        first(capture("^C1008_PRIVATE_ORIGIN repo=[A-Za-z0-9._/-]+ origin=(?<origin>[^ ]+) originHash=[0-9a-f]{64} proofName=[0-9a-f]{64}$").origin, null) as $origin |
        $origin!=null and ($registry.projects[$project].origins|index($origin)!=null)))|not then "unapproved-origin"
      else {schema:1,projectId:$project,origins:$registry.projects[$project].origins} end
      ')" || return 1
    case "$result" in
        '"registry-invalid"') C1609_ORIGINS_REASON=registry-invalid; return 1 ;;
        '"registry-project"') C1609_ORIGINS_REASON=registry-project; return 1 ;;
        '"unapproved-origin"') C1609_ORIGINS_REASON=unapproved-origin; return 1 ;;
    esac
    [[ "$result" = \{*\} ]] || return 1
    C1609_ORIGINS_REASON=''
    if [ "$mode" = memory ]; then
        printf '%s\n' "$result"
    else
        printf '%s\n' "$result" | c1609_persist "$destination"
    fi
}

# The coordinator renews an aged observation through the bound host exchange.
# Direct callers still refuse before Ready/intent when no renewal is available.
c1609_publication_fresh() {
    local -a header
    local proof="${C1008_HOST_PROOF:-}" file name completed now count=0
    [ -n "$proof" ] || return 0
    c1609_custody "$proof" dir || return 1
    now="$(date -u +%s)" || return 1
    C1609_VALID_FROM=0; C1609_VALID_THROUGH=$((now + 960))
    for file in "$proof"/*; do
        [ -e "$file" ] && [ ! -L "$file" ] || return 1
        name="${file##*/}"
        if [[ "$name" =~ ^[0-9a-f]{64}\.bundle$ ]]; then
            c1609_custody "$file" file || return 1
            continue
        fi
        [[ "$name" =~ ^[0-9a-f]{64}$ ]] || return 1
        c1609_custody "$file" file || return 1
        mapfile -t -n 11 header < "$file" || return 1
        [ "${#header[@]}" = 11 ] &&
          [ "${header[0]}" = 'c1008-host-proof 2' ] &&
          [ "${header[1]}" = "operation $C1008_OPERATION" ] &&
          [ "${header[5]}" = "nonce ${C1609_PROOF_NONCE:-}" ] &&
          [ "${header[6]}" = "inventory ${C1609_PROOF_INVENTORY:-}" ] &&
          [[ "${header[10]}" = completed\ * ]] || return 1
        completed="${header[10]#completed }"
        [[ "$completed" =~ ^(0|[1-9][0-9]{0,11})$ ]] &&
          [ "$((now-completed))" -ge -60 ] && [ "$((now-completed))" -le 900 ] || return 1
        if (( completed - 60 > C1609_VALID_FROM )); then C1609_VALID_FROM=$((completed - 60)); fi
        if (( completed + 900 < C1609_VALID_THROUGH )); then C1609_VALID_THROUGH=$((completed + 900)); fi
        count=$((count+1))
    done
    [ "$count" -gt 0 ]
}

# The credential-capable manual entry commissions a short-lived, owner-protected
# host grant after operator authentication. Neither a task token, an actor string
# nor an inventory-authored document is a grant. The operator credential itself
# never crosses to this host record or to an audit helper. Same-account host
# custody is the authority boundary, as it is for the protected Ready record.
c1609_manual_attestation() {
    local phase="$1" fingerprints="$2" digest="$3" mode="${C1008_MODE:-scripted}"
    local file="${C1008_ATTESTATION_FILE:-}" grant canonical now issued expires stamp mount
    case "$mode" in scripted) printf '{}'; return 0 ;; manual) ;; *) return 1 ;; esac
    grant="${C1008_MANUAL_AUTHORITY_FILE:-}"
    [ "$grant" = "$SERVER2_ROOT/manual-authority/$C1008_OPERATION.json" ] || return 1
    for canonical in "$grant" "$file"; do
        c1609_custody "$canonical" file || return 1
        [ "$(stat -c %s -- "$canonical")" -le 1048576 ] || return 1
        # Canonical JSON also rejects duplicate keys, including nested ones.
        [ "$(cat -- "$canonical")" = "$(jq -cS -s 'if length==1 then .[0] else error("attestation") end' "$canonical")" ] || return 1
        [ "$(readlink -e -- "$canonical")" = "$canonical" ] || return 1
        while IFS= read -r mount; do
            [ -n "$mount" ] || return 1
            [[ "$canonical/" != "$mount/"* ]] || return 1
        done < <(printf '%s' "$fingerprints" | jq -r '.[]|select(.!=null)|.Mountpoint')
    done
    jq -e --arg op "$C1008_OPERATION" --arg phase "$phase" --arg digest "$digest" \
      --argjson fingerprints "$fingerprints" --slurpfile grant "$grant" '
      $grant[0] as $g |
      ($g|keys)==["actor","authorityRef","expiresAt","issuedAt","operationId","schema","targets"] and
      $g.schema==1 and $g.operationId==$op and
      ($g.actor|type)=="string" and ($g.actor|test("^[A-Za-z0-9][A-Za-z0-9._:/@-]{0,255}$")) and
      ($g.authorityRef|type)=="string" and ($g.authorityRef|test("^[A-Za-z0-9][A-Za-z0-9._:/@-]{0,255}$")) and
      all([$g.issuedAt,$g.expiresAt][]; type=="string" and test("^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$")) and
      keys==["actor","authorityRef","fingerprints","mode","operationId","phase","previewDigest","reason","schema","targets","utc"] and
      .schema==1 and .mode=="manual" and .phase==$phase and .operationId==$op and
      .actor==$g.actor and .authorityRef==$g.authorityRef and
      (.reason|type)=="string" and (.reason|length)<=4096 and (.reason|test("\\S")) and
      (.utc|type)=="string" and (.utc|test("^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$")) and
      (.targets|type)=="array" and (.targets|length)==4 and (.targets|unique|length)==4 and
      (.targets|sort)==($fingerprints|keys) and (.targets|sort)==($g.targets|sort) and
      .fingerprints==$fingerprints and
      (if $phase=="Preview" then .previewDigest==null
       else .previewDigest==$digest and ($digest|test("^[0-9a-f]{64}$")) end)
      ' "$file" >/dev/null || return 1
    # A phase admitted by this owning shell validates these exact bytes at its
    # admission instant. A fresh invocation always validates against current UTC.
    now="${4:-}"
    if [ -z "$now" ]; then now="$(date -u +%s)" || return 1; fi
    issued="$(date -u -d "$(jq -r .issuedAt "$grant")" +%s)" || return 1
    expires="$(date -u -d "$(jq -r .expiresAt "$grant")" +%s)" || return 1
    stamp="$(date -u -d "$(jq -r .utc "$file")" +%s)" || return 1
    [ "$issued" -le "$((now + 60))" ] && [ "$expires" -ge "$now" ] &&
      [ "$expires" -gt "$issued" ] && [ "$((expires - issued))" -le 900 ] &&
      [ "$((now - stamp))" -ge -60 ] && [ "$((now - stamp))" -le 900 ] || return 1
    jq -cnS --slurpfile attestation "$file" --slurpfile grant "$grant" \
      '{attestation:$attestation[0],authority:$grant[0]}'
}

c1609_admit_manual_preview() {
    [ "${C1008_MODE:-scripted}" = manual ] || return 0
    local snapshot manual now monotonic root
    now="$(date -u +%s)"; monotonic="$(c1609_monotonic_ms)" || return 1
    snapshot="$(c1609_target_snapshot)" || return 1
    manual="$(c1609_manual_attestation Preview "$snapshot" '')" || return 1
    root="$(c1609_retirement_root)"
    jq -cnS --arg op "$C1008_OPERATION" --arg nonce "$C1609_PHASE_NONCE" --argjson now "$now" --argjson monotonic "$monotonic" \
      --arg digest "$(printf '%s\n' "$manual" | sha256sum | cut -d' ' -f1)" \
      '{schema:1,phase:"Preview",operationId:$op,phaseNonce:$nonce,admittedUnix:$now,admittedMonotonicMs:$monotonic,authorityDigest:$digest}' |
        c1609_persist "$root/manual-preview-admission-$C1609_PHASE_NONCE.json" || return 1
    C1609_PREVIEW_ADMITTED_PID="$BASHPID"; C1609_PREVIEW_ADMITTED_AT="$now"
    C1609_PREVIEW_ADMITTED_MONOTONIC="$monotonic"; C1609_PREVIEW_ADMITTED_MANUAL="$manual"
}

# Complete proof artifacts have a deterministic digest on both sides of the
# private control stream. Nothing under an audited volume supplies this path.
c1609_proof_set_digest() {
    local directory="${C1008_HOST_PROOF:-}" file name
    [ -n "$directory" ] || { printf 'none\n'; return 0; }
    c1609_custody "$directory" dir || return 1
    for file in "$directory"/*; do
        name="${file##*/}"; [[ "$name" =~ ^[0-9a-f]{64}(\.bundle)?$ ]] || return 1
        c1609_custody "$file" file || return 1
    done
    (
        for file in "$directory"/*; do
            printf '%s %s\n' "${file##*/}" "$(sha256sum -- "$file" | cut -d' ' -f1)" || exit 1
        done
    ) | LC_ALL=C sort | sha256sum | cut -d' ' -f1
}

# C1609_PROOF_STAGE is the last step reached when the exchange fails (CARD-1689).
c1609_request_host_proof() {
    local kind="$1" objects="$2" previous reply nonce marker name started proof_nonce inventory produced returned_previous returned_objects extra directory file digest root
    C1609_PROOF_STAGE=request
    previous="$(c1609_proof_set_digest)" || return 1
    [ "$previous" = "${C1609_BOUND_PROOF_DIGEST:-none}" ] || return 1
    nonce="$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')" || return 1
    printf 'C1609_PROOF_REQUEST %s %s %s %s %s\n' "$nonce" "$C1609_PHASE_NONCE" "$kind" "$previous" "$objects"
    C1609_PROOF_STAGE=response
    local response
    IFS= read -r -t 600 response || return 1
    C1609_PROOF_STAGE=binding
    if [[ "$response" == "C1609_PROOF_REFUSED $nonce "* ]]; then
        c1609_proof_refused "${response#C1609_PROOF_REFUSED "$nonce" }"
        return 1
    fi
    IFS=' ' read -r marker reply name started proof_nonce inventory produced returned_previous returned_objects extra <<< "$response" || return 1
    [ "$marker" = C1609_PROOF_RESPONSE ] && [ "$reply" = "$nonce" ] && [ -z "$extra" ] &&
      [ "$returned_previous" = "$previous" ] && [ "$returned_objects" = "$objects" ] &&
      [[ "$started" =~ ^[0-9]{1,12}$ && "$proof_nonce" =~ ^[0-9a-f]{32}$ && "$inventory" =~ ^[0-9a-f]{64}$ && "$produced" =~ ^[0-9a-f]{64}$ ]] &&
      [ "$name" = "c1008-proof-$C1008_OPERATION-$started-$proof_nonce" ] &&
      [ "$inventory" = "$C1609_REQUEST_DIGEST" ] || return 1
    directory="${C1609_EXCHANGE_PROOF_ROOT:?}/$name"
    C1008_HOST_PROOF="$directory"; C1008_OPERATION_STARTED="$started"
    C1609_PROOF_NONCE="$proof_nonce"; C1609_PROOF_INVENTORY="$inventory"
    C1609_PROOF_STAGE=freshness
    c1609_publication_fresh || return 1
    C1609_PROOF_STAGE=digest
    digest="$(c1609_proof_set_digest)" || return 1
    [ "$digest" = "$produced" ] || return 1
    C1609_PROOF_STAGE=record
    # Retain graph bytes as well as the intent/response before Ready or effects.
    for file in "$directory"/*; do sync -- "$file" || return 1; done
    sync -- "$directory" || return 1
    root="$(c1609_retirement_root)"
    jq -cnS --arg phase "$C1609_PHASE_NONCE" --arg nonce "$nonce" --arg kind "$kind" --arg previous "$previous" \
      --arg proof "$digest" --arg objects "$objects" --arg inventory "$inventory" \
      '{schema:1,phaseNonce:$phase,exchangeNonce:$nonce,kind:$kind,previousDigest:$previous,proofDigest:$proof,objectsDigest:$objects,inventoryDigest:$inventory}' |
      c1609_persist "$root/exchange-$nonce.json" || return 1
    C1609_BOUND_PROOF_DIGEST="$digest"; C1609_BOUND_OBJECT_DIGEST="$objects"
    C1609_PROOF_STAGE=''
}

# The first structured audit line keeps its bounded stderr field when present.
# Raw Git and Docker stderr never enters the coordinator diagnosis here.
c1609_audit_failure_detail() {
    local detail
    detail="$(sed -n '/^audit check=/{p;q}')" || return 1
    printf '%s\n' "${detail:-audit check=unclassified status= repo=.}"
}

# CARD-2436. The operator accept token is per operation, like the apply token,
# so a value left over from an earlier rollout cannot accept a new loss.
# TEMP_PROJECT is assigned by c590-remote.sh. A standalone source of this file
# leaves it unset, and under set -u the bare expansion aborts before the refusal.
# An absent name is not the temp project.
c1609_accept_loss_enabled() {
    [ -n "${TEMP_PROJECT:-}" ] && [ "${C1008_PROJECT:-}" = "$TEMP_PROJECT" ] &&
      [[ "${C1008_OPERATION:-}" =~ ^c1008[0-9a-f]{32}$ ]] &&
      [ "${ANTIPHON_VOLUME_RETIREMENT_ACCEPT_LOSS:-}" = "enabled-${C1008_OPERATION}" ]
}

# Only audit exit 3 (unpublished) and 4 (dirty) name a listed loss. Every other
# exit, including RecycleGitAuditUnknown, has no finding and stays a refusal.
c1609_listed_loss() {
    case "$1" in
        3) printf 'RecycleUnpublishedWork %s\n' "$2" ;;
        4) printf 'RecycleWorktreeDirty %s\n' "$2" ;;
        *) return 1 ;;
    esac
}

# The apply re-audit proceeds only when its finding is the one on the Ready record.
c1609_ready_lists_loss() {
    local file
    file="$(c1609_retirement_root)/receipt.json"
    c1609_custody "$file" file || return 1
    jq -e --arg finding "$1" '(.acceptedLoss|type)=="string" and .acceptedLoss==$finding' "$file" >/dev/null
}

# Inventory refusals also name the host file holding the structured rows.
c1609_prepare_exchange() {
    [ "${C1609_EXCHANGE:-0}" = 1 ] || return 0
    local root destination out code=0 line empty detail
    [ -z "${C1008_HOST_PROOF:-}" ] || return 1
    root="$(c1609_retirement_root)"; destination="$root/inventory-$C1609_PHASE_NONCE"
    [ ! -e "$destination" ] && [ ! -L "$destination" ] || return 1
    (umask 077; mkdir -- "$destination") || return 1
    out="$root/inventory-$C1609_PHASE_NONCE.out"
    [ ! -e "$out" ] && [ ! -L "$out" ] || return 1
    c1008_audit_readonly inventory > "$out" || code=$?
    sync -- "$out" || return 1
    if [ "$code" != 0 ]; then
        detail="$(c1609_audit_failure_detail < "$out")"
        case "$code" in
            # CARD-2436. The full audit that follows writes or matches the finding.
            3) c1609_accept_loss_enabled || c1008_refuse RecycleUnpublishedWork ;;
            4) c1609_accept_loss_enabled || c1008_refuse RecycleWorktreeDirty ;;
            *) c1008_refuse "RecycleGitAuditUnknown $detail reason=inventory detail=$out" ;;
        esac
    fi
    LC_ALL=C awk '/^C1008_PRIVATE_ORIGIN / {print}' "$out" | LC_ALL=C sort > "$destination/private-origins.txt" || return 1
    if ! c1609_export_trusted_origins "$destination/private-origins.txt" "$destination/trusted-origins.json"; then
        case "${C1609_ORIGINS_REASON:-}" in
            registry-missing|registry-invalid|registry-project) detail="$SERVER2_ROOT/retirement-origins.json" ;;
            unapproved-origin) detail="$destination/private-origins.txt" ;;
            *) return 1 ;;
        esac
        c1008_refuse "RecycleGitAuditUnknown reason=$C1609_ORIGINS_REASON detail=$detail"
    fi
    : > "$destination/published-objects.txt"
    jq -cnS '{accepted:true,diagnosis:"",exit:0}' | c1609_persist "$destination/c590-result.json" || return 1
    for line in private-origins.txt published-objects.txt; do sync -- "$destination/$line" || return 1; done
    sync -- "$destination" || return 1
    C1609_EXCHANGE_DIRECTORY="$destination"
    C1609_REQUEST_DIGEST="$(sha256sum "$destination/private-origins.txt" | cut -d' ' -f1)" || return 1
    empty="$(sha256sum "$destination/published-objects.txt" | cut -d' ' -f1)" || return 1
    C1609_BOUND_PROOF_DIGEST=none; C1609_BOUND_OBJECT_DIGEST="$empty"
    if [ -s "$destination/private-origins.txt" ] && ! c1609_request_host_proof initial "$empty"; then
        c1008_refuse "RecycleGitAuditUnknown reason=proof-exchange stage=${C1609_PROOF_STAGE:-request}"
    fi
}

# Re-observe repo->origin bindings and the host approval registry inside this
# invocation, after the content scan and before renewing publication authority.
c1609_accept_binding_clock() {
    local file="$1" began="$2" line boot namespace started now host_boot host_namespace
    local record_re='^C1609_BINDING_CLOCK boot=([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}) namespace=(time:\[[0-9]+\]|global) started=(0|[1-9][0-9]{0,15})$'
    [[ "$began" =~ ^(0|[1-9][0-9]{0,15})$ ]] || return 1
    line="$(LC_ALL=C awk '/^C1609_BINDING_CLOCK/ {line=$0; n++} END {if(n!=1) exit 2; print line}' "$file")" || return 1
    [[ "$line" =~ $record_re ]] || return 1
    boot="${BASH_REMATCH[1]}"; namespace="${BASH_REMATCH[2]}"; started="${BASH_REMATCH[3]}"
    read -r host_boot < /proc/sys/kernel/random/boot_id || return 1
    [ -d /proc/self/ns ] && [ -r /proc/self/ns ] && [ -x /proc/self/ns ] || return 1
    if [ -e /proc/self/ns/time ] || [ -L /proc/self/ns/time ]; then
        host_namespace="$(readlink /proc/self/ns/time)" || return 1
    elif [ ! -e /proc/self/ns/time_for_children ] && [ ! -L /proc/self/ns/time_for_children ]; then
        host_namespace=global
    else
        return 1
    fi
    [ "$boot" = "$host_boot" ] && [ "$namespace" = "$host_namespace" ] || return 1
    now="$(c1609_monotonic_ms)" || return 1
    [ "$started" -ge "$began" ] && [ "$started" -le "$now" ] || return 1
    C1609_CONTROL_STARTED="$started"
}

c1609_recheck_origin_bindings() {
    local directory="${C1609_EXCHANGE_DIRECTORY:?}" nonce out requests trusted began
    began="$(c1609_monotonic_ms)" || return 1
    nonce="$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')" || return 1
    out="$directory/live-inventory-$nonce.out"
    requests="$directory/live-origins-$nonce.txt"
    C1008_HOST_PROOF= c1008_audit_readonly inventory > "$out" || return 1
    # Only this invocation's confirmed removal ends tmp's local binding.
    # Keep renewing the full proof and registry. Work must still match live.
    LC_ALL=C awk -v removed="${c1609_tmp_removed:-0}" '
        FILENAME == ARGV[1] { if (removed && /^C1008_PRIVATE_ORIGIN repo=\.\/tmp(\/| )/) print; next }
        /^C1008_PRIVATE_ORIGIN / { print }
    ' "$directory/private-origins.txt" "$out" | LC_ALL=C sort > "$requests" || return 1
    cmp -s "$directory/private-origins.txt" "$requests" || return 1
    if [ -s "$requests" ]; then
        trusted="$(c1609_export_trusted_origins "$requests" '' memory)" || return 1
        cmp -s "$directory/trusted-origins.json" <(printf '%s\n' "$trusted") || return 1
    fi
    if [ "${1:-}" = effect ] && [ -n "${C1008_HOST_PROOF:-}" ]; then
        c1609_accept_binding_clock "$out" "$began" || return 1
    fi
}

# Compare exchange time with the same nonce in coordinator-controls.jsonl.
# Record before the final fence so observation overhead is charged too.
c1609_window_step() {
    [ -n "${C1609_WINDOW_NONCE:-}" ] && [ -n "${C1008_HOST_PROOF:-}" ] || return 0
    local now load ignored
    now="$(c1609_monotonic_ms)" || return 1
    read -r load ignored < /proc/loadavg || load=unknown
    printf 'C1609_WINDOW nonce=%s step=%s ms=%s elapsed=%s load=%s\n' "$C1609_WINDOW_NONCE" "$1" \
        "$((now - C1609_WINDOW_LAST))" "$((now - C1609_CONTROL_STARTED))" "$load" >> "$CASE_DIR/c1609-window.log" || return 1
    C1609_WINDOW_LAST="$now"
}

c1609_publication_gate() {
    C1609_WINDOW_REFUSAL=
    C1609_REFRESH_PURPOSE=
    local purpose="${1:-apply}" source directory objects before attempt
    if [ "${C1609_EXCHANGE:-0}" != 1 ]; then
        # A sealed proof is an offline observation, never a live-origin grant.
        # Empty/no-Git inventories need no origin; supplied proofs need the host.
        if [ -n "${C1008_HOST_PROOF:-}" ]; then
            c1609_publication_diagnostic exchange-required null || return 1
            printf 'C1609_PUBLICATION_REFUSAL stage=exchange-required elapsed_ms=unstarted limit_ms=%s\n' "$C1609_EFFECT_WINDOW_MS" >&2
            return 1
        fi
        c1609_publication_fresh; return
    fi
    directory="${C1609_EXCHANGE_DIRECTORY:?}"
    source="$CASE_DIR/apply-audit.out"
    [ "${C1008_DRY_RUN:-0}" != 1 ] || source="$CASE_DIR/preview-audit.out"
    c1609_custody "$source" file || return 1
    [ ! -e "$directory/published-objects.next" ] && [ ! -L "$directory/published-objects.next" ] || return 1
    c1609_custody "$directory/published-objects.txt" file || return 1
    LC_ALL=C awk '/^C1609_PROVED_OBJECT / {print}' "$source" | LC_ALL=C sort -u > "$directory/published-objects.next" || return 1
    while IFS= read -r objects; do
        [[ "$objects" =~ ^C1609_PROVED_OBJECT\ repo=[A-Za-z0-9._/-]+\ object=[0-9a-f]{40}\ type=(commit|tag|tree|blob)$ ]] || return 1
    done < "$directory/published-objects.next"
    sync -- "$directory/published-objects.next" && mv -T -- "$directory/published-objects.next" "$directory/published-objects.txt" && sync -- "$directory" || return 1
    objects="$(sha256sum "$directory/published-objects.txt" | cut -d' ' -f1)" || return 1
    if [ -e "$directory/objects-$objects.txt" ] || [ -L "$directory/objects-$objects.txt" ]; then
        c1609_custody "$directory/objects-$objects.txt" file && cmp -s "$directory/published-objects.txt" "$directory/objects-$objects.txt" || return 1
    else
        cp -- "$directory/published-objects.txt" "$directory/objects-$objects.txt" && sync -- "$directory/objects-$objects.txt" && sync -- "$directory" || return 1
    fi
    before="$(c1609_proof_set_digest)" || return 1
    [ "$before" = "$C1609_BOUND_PROOF_DIGEST" ] || return 1
    c1609_recheck_origin_bindings || return 1
    for attempt in 1 2; do
        if [ -n "${C1008_HOST_PROOF:-}" ]; then
            # Renew for EVERY gate, including unchanged object sets inside 900s.
            c1609_request_host_proof renew "$objects" || return 1
        fi
        # A network proof may take minutes. Refresh all live facts after that
        # work, then check whether the bounded census itself aged publication.
        c1008_status_proof; c1008_references "$C1008_CENSUS" '[]'
        if c1609_publication_fresh; then break; fi
        [ "$attempt" != 2 ] || return 1
    done
    # Prepare inputs and render/flush the complete evidence before the final
    # observation. Only a fixed number of payload writes/renames remain afterward.
    if [ "$purpose" = ready ]; then c1609_prepare_ready_receipt || return 1; fi
    c1609_live_control "$purpose" "$objects" || return 1
    C1609_REFRESH_PURPOSE="$purpose"
    c1609_effect_publication_fresh control
}

c1609_live_control() {
    local purpose="$1" objects="$2" nonce marker reply returned_proof returned_objects returned_purpose extra root pending now
    nonce="$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')" || return 1
    # Stage only private bytes. The nonce-bound reply authorizes the canonical rename.
    root="$(c1609_retirement_root)"
    c1609_custody "$root" dir || return 1
    [ ! -e "$root/control-$nonce.json" ] && [ ! -L "$root/control-$nonce.json" ] || return 1
    pending="$(umask 077; mktemp "$root/record.XXXXXXXX")" || return 1
    jq -cnS --arg phase "$C1609_PHASE_NONCE" --arg nonce "$nonce" --arg purpose "$purpose" --arg proof "$C1609_BOUND_PROOF_DIGEST" --arg objects "$objects" \
      '{schema:1,phaseNonce:$phase,exchangeNonce:$nonce,purpose:$purpose,proofDigest:$proof,objectsDigest:$objects}' > "$pending" || return 1
    sync -- "$pending" || return 1
    C1609_CONTROL_STARTED="$(c1609_monotonic_ms)" || return 1
    c1609_recheck_origin_bindings effect || return 1
    C1609_WINDOW_NONCE="$nonce"; C1609_WINDOW_LAST="$C1609_CONTROL_STARTED"
    c1609_window_step bindings || return 1
    # The 11s fence starts here. Origin answers after this read, so a slow
    # binding observation does not age the proof and the answer is not younger
    # than the question.
    C1609_CONTROL_STARTED="$(c1609_monotonic_ms)" || return 1
    printf 'C1609_CONTROL_REQUEST %s %s %s %s\n' "$nonce" "$purpose" "$C1609_BOUND_PROOF_DIGEST" "$objects"
    if ! IFS=' ' read -r -t 10 marker reply returned_purpose returned_proof returned_objects extra; then
        c1609_window_step exchange
        c1609_effect_publication_fresh control
        return 1
    fi
    c1609_window_step exchange || return 1
    [ "$marker" = C1609_CONTROL_RESPONSE ] && [ "$reply" = "$nonce" ] && [ "$returned_purpose" = "$purpose" ] &&
      [ "$returned_proof" = "$C1609_BOUND_PROOF_DIGEST" ] && [ "$returned_objects" = "$objects" ] && [ -z "$extra" ] || return 1
    mv -T -- "$pending" "$root/control-$nonce.json" && sync -- "$root" || return 1
    # Only time can age the proof set admitted just above. Its paths are owned by this exchange.
    if [ -n "${C1008_HOST_PROOF:-}" ]; then
        now="$(date -u +%s)" || return 1
        (( now >= C1609_VALID_FROM && now <= C1609_VALID_THROUGH )) || return 1
    fi
}

# Persist only fixed fields, never the control stream, URLs or raw stderr. The
# case copy travels through the bridge's existing evidence scp even on refusal.
c1609_publication_diagnostic() {
    local stage="$1" elapsed="$2" root file record
    case "$stage" in control|ready-published|effect|exchange-required) ;; *) return 1 ;; esac
    [[ "$elapsed" =~ ^-?[0-9]{1,16}$ || "$elapsed" = null ]] || return 1
    root="$(c1609_retirement_root)"; file="$root/publication-diagnostics.jsonl"
    c1609_custody "$root" dir || return 1
    if [ -e "$file" ] || [ -L "$file" ]; then
        c1609_custody "$file" file && [ "$(stat -c %s -- "$file")" -le 7680 ] || return 1
    fi
    record="$(jq -cnS --arg stage "$stage" --arg phase "${C1609_PHASE_NONCE:-}" --argjson elapsed "$elapsed" --argjson limit "$C1609_EFFECT_WINDOW_MS" \
      '{schema:1,phaseNonce:$phase,stage:$stage,elapsedMs:$elapsed,limitMs:$limit}')" || return 1
    { if [ -f "$file" ]; then cat -- "$file"; fi; printf '%s\n' "$record"; } | c1609_persist "$file" || return 1
    printf '%s\n' "$record" | c1609_persist "$CASE_DIR/c1609-publication-diagnostic.json"
}

# FD8 excludes supported content writers, but the origin can withdraw a ref.
# Replace an expired success once with a new binding observation and nonce-bound
# advertisement for the same proof and objects. Never replay a receipt or intent.
c1609_effect_publication_fresh() {
    [ -n "${C1008_HOST_PROOF:-}" ] || return 0
    local now elapsed stage="${1:-effect}" load ignored purpose
    [[ "${C1609_CONTROL_STARTED:-}" =~ ^[0-9]+$ ]] || return 1
    [[ "${C1609_EFFECT_WINDOW_MS:-}" =~ ^[1-9][0-9]{0,5}$ ]] || return 1
    while :; do
        c1609_window_step "$stage" || return 1
        now="$(c1609_monotonic_ms)" || return 1
        elapsed=$((now-C1609_CONTROL_STARTED))
        if (( elapsed >= 0 && elapsed <= C1609_EFFECT_WINDOW_MS )); then return 0; fi
        [ "$elapsed" -gt "$C1609_EFFECT_WINDOW_MS" ] && [ -n "${C1609_REFRESH_PURPOSE:-}" ] || break
        purpose="$C1609_REFRESH_PURPOSE"
        C1609_REFRESH_PURPOSE=
        c1609_live_control "$purpose" "$C1609_BOUND_OBJECT_DIGEST" || return 1
        if [ "$stage" = effect ]; then c1609_recheck_target "$purpose" || return 1; fi
    done
    read -r load ignored < /proc/loadavg || load=unknown
    C1609_WINDOW_REFUSAL="RecycleGitAuditUnknown reason=proof-stale took $elapsed of $C1609_EFFECT_WINDOW_MS ms, load $load"
    printf 'C1609_EFFECT_WINDOW stage=%s elapsed_ms=%s limit_ms=%s\n' "$stage" "$elapsed" "$C1609_EFFECT_WINDOW_MS" >&2
    c1609_publication_diagnostic "$stage" "$elapsed" || return 1
    return 1
}

c1609_recheck_target() {
    local name="$1" file current expected daemon
    file="$(c1609_retirement_root)/receipt.json"
    c1609_custody "$file" file || return 1
    daemon="$(docker info --format '{{.ID}}')" || return 1
    [ "$daemon" = "$(jq -r .daemon "$file")" ] || return 1
    current="$(c1609_target_snapshot "$name")" || return 1
    expected="$(jq -cS --arg name "$name" '{($name):.fingerprints[$name]}' "$file")" || return 1
    [ "$current" = "$expected" ]
}

c1609_prepare_ready_receipt() {
    C1609_READY_PREPARED_PID=
    local root targets digest now daemon nonce snapshot manual admission_time='' monotonic elapsed rows file
    root="$(c1609_retirement_root)"
    [ ! -e "$root/closure.json" ] && [ ! -L "$root/closure.json" ] &&
      [ ! -e "$root/close-pending.json" ] && [ ! -L "$root/close-pending.json" ] || return 1
    c1609_custody "$SERVER2_ROOT" dir || return 1
    [ ! -L "$SERVER2_ROOT/retirement" ] && [ ! -L "$root" ] || return 1
    (umask 077; mkdir -p -- "$root") || return 1
    c1609_custody "$root" dir || return 1
    c1609_custody "$CASE_DIR/preview-audit.out" file || return 1
    targets="$(printf '%s\n' "${C1008_TARGETS[@]}" | jq -R . | jq -sc .)" || return 1
    snapshot="$(c1609_target_snapshot)" || return 1
    if [ "${C1609_PREVIEW_ADMITTED_PID:-}" = "$BASHPID" ]; then
        now="$(date -u +%s)"; monotonic="$(c1609_monotonic_ms)" || return 1
        elapsed=$((monotonic - C1609_PREVIEW_ADMITTED_MONOTONIC))
        [ "$elapsed" -ge 0 ] && [ "$(((now-C1609_PREVIEW_ADMITTED_AT)*1000-elapsed))" -ge -60000 ] &&
          [ "$(((now-C1609_PREVIEW_ADMITTED_AT)*1000-elapsed))" -le 60000 ] || return 1
        admission_time="$C1609_PREVIEW_ADMITTED_AT"
    fi
    manual="$(c1609_manual_attestation Preview "$snapshot" '' "$admission_time")" || return 1
    [ -z "$admission_time" ] || [ "$manual" = "$C1609_PREVIEW_ADMITTED_MANUAL" ] || return 1
    daemon="$(docker info --format '{{.ID}}')" || return 1
    [ -n "$daemon" ] && [[ "$daemon" != *[$'\n\r\t']* ]] || return 1
    digest="$(c1609_inventory_digest "$CASE_DIR/preview-audit.out")" || return 1
    nonce="$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')" || return 1
    [[ "$nonce" =~ ^[0-9a-f]{32}$ ]] || return 1
    [ ! -e "$root/preview-$nonce.json" ] && [ ! -L "$root/preview-$nonce.json" ] || return 1
    C1609_READY_PREPARED_ROOT="$root"
    C1609_READY_PREPARED_NONCE="$nonce"
    C1609_READY_PREPARED_JSON="$(jq -cn --arg op "$C1008_OPERATION" --arg project "$C1008_PROJECT" --arg now "" \
        --arg digest "$digest" --arg image "${C994_IMAGE:-}" --arg daemon "$daemon" \
        --arg retiredAt "$C1008_RETIRED_AT" --arg nonce "$nonce" --argjson targets "$targets" --argjson fingerprints "$snapshot" \
        --arg mode "${C1008_MODE:-scripted}" --argjson manual "$manual" --arg loss "${C1609_ACCEPTED_LOSS:-}" \
        '({schema:2,policyVersion:1,operationId:$op,project:$project,mode:$mode,state:"Ready",consumed:false,
          targets:$targets,image:$image,inventoryDigest:$digest,readyAt:$now,daemon:$daemon,
          retiredAt:$retiredAt,phaseNonce:$nonce,fingerprints:$fingerprints} + $manual +
          (if $loss=="" then {} else {acceptedLoss:$loss} end))')" || return 1
    # This work scales with the audit size. Keep the staged rendering private,
    # durable and non-authorizing until fresh binding/approval/control succeeds.
    rows="$(umask 077; mktemp -d "$root/render-$nonce.XXXXXXXX")" || return 1
    c1609_copy_preview_rows "$rows" Ready || return 1
    sync -- "$rows/audit.txt" "$rows/findings.jsonl" "$rows/proof.md" "$rows" || return 1
    for file in preview.json receipt.json audit.txt findings.jsonl proof.md; do
        if [ -e "$root/$file" ] || [ -L "$root/$file" ]; then c1609_custody "$root/$file" file || return 1; fi
    done
    for file in audit.txt findings.jsonl proof.md; do c1609_custody "$rows/$file" file || return 1; done
    C1609_READY_PREPARED_ROWS="$rows"
    C1609_READY_PREPARED_PID="$BASHPID"
}

c1609_write_ready_receipt() {
    local root nonce now prepared file nonce_tmp preview_tmp receipt_tmp rows
    if [ "${C1609_READY_PREPARED_PID:-}" != "$BASHPID" ]; then
        c1609_prepare_ready_receipt || return 1
    fi
    root="$C1609_READY_PREPARED_ROOT"; nonce="$C1609_READY_PREPARED_NONCE"
    rows="$C1609_READY_PREPARED_ROWS"
    prepared="$C1609_READY_PREPARED_JSON"
    C1609_READY_PREPARED_PID=; C1609_READY_PREPARED_JSON=
    nonce_tmp="$rows/nonce"; preview_tmp="$rows/preview"; receipt_tmp="$rows/receipt"
    now="$(date -u +%Y-%m-%dT%H:%M:%SZ)" || return 1
    prepared="$(jq -cS --arg now "$now" '.readyAt=$now' <<< "$prepared")" || return 1
    (umask 077; for file in "$nonce_tmp" "$preview_tmp" "$receipt_tmp"; do
        printf '%s\n' "$prepared" > "$file" || exit 1
    done) || return 1
    # Flush every payload before any canonical Ready path is published. The
    # authoritative receipt is renamed last; one directory flush covers all names.
    sync -- "$nonce_tmp" "$preview_tmp" "$receipt_tmp" || return 1
    c1609_phase_preview_issued || return 1
    mv -T -- "$nonce_tmp" "$root/preview-$nonce.json" || return 1
    mv -T -- "$preview_tmp" "$root/preview.json" || return 1
    for file in audit.txt findings.jsonl proof.md; do
        mv -T -- "$rows/$file" "$root/$file" || return 1
    done
    # Set before the authoritative rename: even a subsequent directory fsync
    # refusal must revoke this invocation's Ready, never an earlier preview.
    C1609_READY_INSTALLED_NONCE="$nonce"; C1609_READY_INSTALLED_PID="$BASHPID"
    mv -T -- "$receipt_tmp" "$root/receipt.json" || return 1
    sync -- "$rows" "$root"
}

c1609_invalidate_ready_receipt() {
    [ "${C1609_READY_INSTALLED_PID:-}" = "$BASHPID" ] || return 0
    local file="$(c1609_retirement_root)/receipt.json"
    C1609_READY_INVALIDATION_FAILED=1
    c1609_read_canonical "$file" >/dev/null || return 1
    jq -e --arg nonce "$C1609_READY_INSTALLED_NONCE" --arg op "$C1008_OPERATION" \
      '.phaseNonce==$nonce and .operationId==$op and (.state=="Ready" or .state=="Refused")' "$file" >/dev/null || return 1
    jq '.state="Refused" | .consumed=true' "$file" | c1609_persist "$file" || return 1
    C1609_READY_INVALIDATION_FAILED=0
}

c1609_write_refused_preview() {
    local root reason="$1"
    root="$(c1609_retirement_root)"
    if [ -L "$SERVER2_ROOT/retirement" ] || [ -L "$root" ]; then
        return 0
    fi
    mkdir -p -- "$root" || return 0
    c1609_copy_preview_rows "$root" Refused || return 0
    printf '%s\n' "reason: $reason" >> "$root/proof.md" || return 0
}

c1609_require_ready_preview() {
    local action="${1:-consume}" root file tmp canonical now ready age daemon current digest nonce manual
    local observed monotonic elapsed admission_time=''
    case "$action" in admit|consume) ;; *) return 1 ;; esac
    # Fail closed even when phase_begin did not run. A Ready receipt whose
    # revocation persist failed stays Ready while its lifecycle is still active.
    c1609_require_finished_phase || return 1
    root="$(c1609_retirement_root)"
    [ ! -e "$root/closure.json" ] && [ ! -L "$root/closure.json" ] &&
      [ ! -e "$root/close-pending.json" ] && [ ! -L "$root/close-pending.json" ] || return 1
    file="$root/receipt.json"
    c1609_custody "$file" file || { printf 'reason=preview-required\n'; return 1; }
    [ "$(stat -c %s -- "$file")" -le 1048576 ] || return 1
    nonce="$(jq -er '.phaseNonce | select(type=="string" and test("^[0-9a-f]{32}$"))' "$file")" || return 1
    for tmp in "$root/preview-$nonce.json"; do
        c1609_custody "$tmp" file || { printf 'reason=preview-required\n'; return 1; }
    done
    # Only the writer's canonical representation is accepted. Duplicate keys,
    # including nested duplicates, cannot equal their reserialized JSON object.
    canonical="$(jq -cS -s 'if length==1 then .[0] else error("envelope") end' "$file")" || return 1
    [ "$(cat -- "$file")" = "$canonical" ] && cmp -s -- "$file" "$root/preview-$nonce.json" || return 1
    jq -e --arg op "$C1008_OPERATION" --arg project "$C1008_PROJECT" --arg mode "${C1008_MODE:-scripted}" '
      type=="object" and
      (keys==(["schema","policyVersion","operationId","project","mode","state","consumed","targets","image",
                "inventoryDigest","readyAt","daemon","retiredAt","phaseNonce","fingerprints"] +
                (if $mode=="manual" then ["attestation","authority"] else [] end) +
                (if has("acceptedLoss") then ["acceptedLoss"] else [] end)|sort)) and
      ((has("acceptedLoss")|not) or ((.acceptedLoss|type)=="string" and
        (.acceptedLoss|test("^Recycle(UnpublishedWork|WorktreeDirty) audit check=")))) and
      .schema==2 and .policyVersion==1 and .state=="Ready" and .consumed==false and .mode==$mode and
      ($mode=="scripted" or $mode=="manual") and
      .operationId==$op and .project==$project and (.targets|type)=="array" and
      (.targets|length)==4 and (.targets|unique|length)==4 and
      (.fingerprints|type)=="object" and ((.fingerprints|keys)==(.targets|sort)) and
      (.phaseNonce|type)=="string" and (.phaseNonce|test("^[0-9a-f]{32}$")) and
      (.readyAt|type)=="string" and (.readyAt|test("^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$")) and
      (.inventoryDigest|type)=="string" and (.inventoryDigest|test("^[0-9a-f]{64}$"))
    ' "$file" >/dev/null || return 1
    if [ -n "${C1008_EXPECTED_PROOF_DIGEST:-}" ]; then
        digest="$(sha256sum "$file" | cut -d' ' -f1)" || return 1
        [ "$digest" = "$C1008_EXPECTED_PROOF_DIGEST" ] || return 1
    fi
    now="$(date -u +%s)" || return 1
    observed="$now"
    digest="$(sha256sum "$file" | cut -d' ' -f1)" || return 1
    # The cache is deliberately process-local, reset at every entry and bound to
    # the immutable Preview bytes. It cannot be imported by Resume or a child.
    if [ "$action" = consume ] && [ "${C1609_ADMITTED_PID:-}" = "$BASHPID" ]; then
        [ "${C1609_ADMITTED_DIGEST:-}" = "$digest" ] || return 1
        monotonic="$(c1609_monotonic_ms)" || return 1
        [[ "$monotonic" =~ ^[0-9]+$ && "${C1609_ADMITTED_MONOTONIC:-}" =~ ^[0-9]+$ &&
           "${C1609_ADMITTED_AT:-}" =~ ^[0-9]+$ && "$now" =~ ^[0-9]+$ ]] || return 1
        elapsed=$((monotonic - C1609_ADMITTED_MONOTONIC))
        # Clock uncertainty refuses. The existing content/helper/live-call
        # deadlines still bound execution; Preview age is only admission policy.
        [ "$elapsed" -ge 0 ] &&
          [ "$(( (now - C1609_ADMITTED_AT) * 1000 - elapsed ))" -ge -60000 ] &&
          [ "$(( (now - C1609_ADMITTED_AT) * 1000 - elapsed ))" -le 60000 ] || return 1
        admission_time="$C1609_ADMITTED_AT"
        now="$admission_time"
    fi
    ready="$(date -u -d "$(jq -r .readyAt "$file")" +%s)" || return 1
    [[ "$now" =~ ^[0-9]+$ && "$ready" =~ ^[0-9]+$ ]] || return 1
    age=$((now - ready))
    [ "$age" -ge -60 ] && [ "$age" -le 900 ] || return 1
    ready="$(date -u -d "$(jq -r .retiredAt "$file")" +%s)" || return 1
    [ "$ready" = "$(date -u -d "$C1008_RETIRED_AT" +%s)" ] || return 1
    daemon="$(docker info --format '{{.ID}}')" || return 1
    [ "$daemon" = "$(jq -r .daemon "$file")" ] || return 1
    current="$(c1609_target_snapshot)" || return 1
    [ "$current" = "$(jq -cS .fingerprints "$file")" ] || return 1
    manual="$(c1609_manual_attestation Apply "$current" "$digest" "$admission_time")" || return 1
    if [ -n "$admission_time" ]; then
        [ "$manual" = "${C1609_ADMITTED_MANUAL:-}" ] || return 1
    fi
    if [ "$action" = admit ]; then
        monotonic="$(c1609_monotonic_ms)" || return 1
        [[ "$monotonic" =~ ^[0-9]+$ ]] || return 1
        # Admission records are append-only phase evidence, never Ready or a
        # substitute for the still-required fresh inventory/publication checks.
        tmp="$root/admission-${C1609_PHASE_NONCE:?}.json"
        [ ! -e "$tmp" ] && [ ! -L "$tmp" ] || return 1
        jq -cnS --arg digest "$digest" --arg op "$C1008_OPERATION" --arg nonce "$C1609_PHASE_NONCE" \
          --argjson utc "$observed" --argjson monotonic "$monotonic" \
          '{schema:1,phase:"Apply",operationId:$op,phaseNonce:$nonce,previewDigest:$digest,
            admittedUnix:$utc,admittedMonotonicMs:$monotonic}' | c1609_persist "$tmp" || return 1
        C1609_ADMITTED_PID="$BASHPID"; C1609_ADMITTED_DIGEST="$digest"
        C1609_ADMITTED_AT="$observed"; C1609_ADMITTED_MONOTONIC="$monotonic"; C1609_ADMITTED_MANUAL="$manual"
        return 0
    fi
    if [ -n "${C1609_APPLY_INVENTORY_FILE:-}" ]; then
        digest="$(c1609_inventory_digest "$C1609_APPLY_INVENTORY_FILE")" || return 1
        [ "$digest" = "$(jq -r .inventoryDigest "$file")" ] || return 1
    fi
    jq --argjson manual "$manual" '.consumed=true | .state="Applying" |
      if .mode=="manual" then .applyAttestation=$manual.attestation | .applyAuthority=$manual.authority else . end' \
      "$file" | c1609_persist "$file" || return 1
    printf 'C1609_RETIREMENT state=Applying operation=%s\n' "$C1008_OPERATION"
}

c1609_mark_partial_refused() {
    local root file tmp
    root="$(c1609_retirement_root)"
    file="$root/receipt.json"
    if [ ! -f "$file" ] || [ -L "$file" ]; then
        return 0
    fi
    jq '.state=(if ((.intents // [])|length)>0 then "PartialRefused" else "Refused" end)' "$file" |
        c1609_persist "$file"
}

# Read-only Resume decision for both the admission hint and actual Resume.
# The census already proved all targets absent. Actual Resume observes each
# incarnation and also has the live retirement timestamp. Both callers supply
# a canonical receipt, and own the preview path and pending observations.
c1609_resume_precheck() {
    local file="$1" source="$2" nonce targets daemon stamp name current original intent
    nonce="$(jq -er '.phaseNonce|select(type=="string" and test("^[0-9a-f]{32}$"))' "$file")" || return 1
    preview="${file%/*}/preview-$nonce.json"
    c1609_custody "$preview" file || return 1
    targets="$(printf '%s\n' "${C1008_TARGETS[@]}" | jq -R . | jq -sc 'sort')" || return 1
    jq -e --arg op "$C1008_OPERATION" --arg project "$C1008_PROJECT" --arg mode "${C1008_MODE:-scripted}" --argjson targets "$targets" \
      --slurpfile preview "$preview" '
      . as $r | $preview[0] as $p |
      .schema==2 and .policyVersion==1 and .operationId==$op and .project==$project and .mode==$mode and
      .consumed==true and .owner==null and
      (.state=="Applying" or .state=="PartialRefused" or .state=="Refused" or .state=="Completed") and
      $p.state=="Ready" and $p.consumed==false and
      (del(.state,.consumed,.owner,.intents,.effects,.applyAttestation,.applyAuthority)==($p|del(.state,.consumed))) and
      (if $mode=="manual" then
        (.applyAttestation|keys)==["actor","authorityRef","fingerprints","mode","operationId","phase","previewDigest","reason","schema","targets","utc"] and
        .applyAttestation.schema==1 and .applyAttestation.mode=="manual" and .applyAttestation.phase=="Apply" and
        .applyAttestation.operationId==$op and .applyAttestation.fingerprints==$p.fingerprints and
        .applyAttestation.targets==$p.targets and .applyAttestation.actor==$p.attestation.actor and
        .applyAttestation.authorityRef==$p.attestation.authorityRef and
        (.applyAuthority|keys)==["actor","authorityRef","expiresAt","issuedAt","operationId","schema","targets"] and
        .applyAuthority.schema==1 and .applyAuthority.operationId==$op and
        .applyAuthority.actor==$p.attestation.actor and .applyAuthority.authorityRef==$p.attestation.authorityRef
       else (has("applyAttestation")|not) and (has("applyAuthority")|not) end) and
      (.targets|sort)==$targets and (.fingerprints|keys)==$targets and
      ((.intents // [])|type)=="array" and ((.effects // [])|type)=="array" and
      ((.intents // [])|map(.name)|length)==((.intents // [])|map(.name)|unique|length) and
      ((.effects // [])|map(.name)|length)==((.effects // [])|map(.name)|unique|length) and
      all(.intents[]?; . as $i | keys==["intent","name","result"] and
        ($targets|index($i.name)!=null) and $r.fingerprints[$i.name]!=null and .intent=="remove" and
        (.result=="pending" or .result=="removed" or .result=="removed-observed")) and
      all(.effects[]?; . as $e | keys==["name","result"] and ($targets|index($e.name)!=null) and
        (if .result=="alreadyAbsent" then $r.fingerprints[$e.name]==null
         else (.result=="removed" or .result=="removed-observed") and
           any($r.intents[]?; .name==$e.name and .result==$e.result) end)) and
      all(.intents[]?; . as $i | if .result=="pending" then all($r.effects[]?; .name!=$i.name)
        else any($r.effects[]?; .name==$i.name and .result==$i.result) end)
      ' "$file" >/dev/null || return 1
    if [ -n "${C1008_EXPECTED_PROOF_DIGEST:-}" ]; then
        [ "$(sha256sum "$file" | cut -d' ' -f1)" = "$C1008_EXPECTED_PROOF_DIGEST" ] || return 1
    fi
    daemon="$(docker info --format '{{.ID}}')" || return 1
    [ "$daemon" = "$(jq -r .daemon "$file")" ] || return 1
    stamp="$(date -u -d "$(jq -r .retiredAt "$file")" +%s)" || return 1
    if [ "$source" = live ]; then
        [ "$stamp" = "$(date -u -d "$C1008_RETIRED_AT" +%s)" ] || return 1
    fi
    for name in "${C1008_TARGETS[@]}"; do
        case "$source" in
            absent) current=null ;;
            live)
                current="$(c1609_target_snapshot "$name")" || return 1
                current="$(printf '%s' "$current" | jq -cS --arg name "$name" '.[$name]')" || return 1 ;;
            *) return 1 ;;
        esac
        original="$(jq -cS --arg name "$name" '.fingerprints[$name]' "$file")" || return 1
        intent="$(jq -r --arg name "$name" '[.intents[]?|select(.name==$name)][0].result // "none"' "$file")" || return 1
        if [ "$current" = null ]; then
            if [ "$original" != null ]; then
                case "$intent" in
                    pending) observed+=("$name") ;;
                    removed|removed-observed) ;;
                    *) return 1 ;;
                esac
            fi
        else
            [ "$current" = "$original" ] && { [ "$intent" = none ] || [ "$intent" = pending ]; } || return 1
        fi
    done
}

c1609_prepare_resume() {
    local root file preview name manual manual_digest
    local -a observed=()
    root="$(c1609_retirement_root)"; file="$root/receipt.json"
    [ ! -e "$root/closure.json" ] && [ ! -L "$root/closure.json" ] &&
      [ ! -e "$root/close-pending.json" ] && [ ! -L "$root/close-pending.json" ] || return 1
    c1609_read_canonical "$file" >/dev/null || return 1
    c1609_resume_precheck "$file" live || return 1
    manual="$(c1609_manual_attestation Apply "$(jq -cS .fingerprints "$preview")" "$(sha256sum "$preview" | cut -d' ' -f1)")" || return 1
    if [ "${C1008_MODE:-scripted}" = manual ]; then
        manual_digest="$(printf '%s\n' "$manual" | sha256sum | cut -d' ' -f1)" || return 1
        if [ -e "$root/resume-authority-$manual_digest.json" ] || [ -L "$root/resume-authority-$manual_digest.json" ]; then
            [ "$(c1609_read_canonical "$root/resume-authority-$manual_digest.json")" = "$manual" ] || return 1
        else
            printf '%s\n' "$manual" | c1609_persist "$root/resume-authority-$manual_digest.json" || return 1
        fi
    fi
    jq '.state="Applying"' "$file" | c1609_persist "$file" || return 1
    for name in "${observed[@]}"; do
        c1609_target_result "$name" removed-observed || return 1
    done
}

c1609_target_intent() {
    local name="$1" file
    file="$(c1609_retirement_root)/receipt.json"
    c1609_custody "$file" file || return 1
    jq -e --arg name "$name" '.state=="Applying" and .consumed==true and
        (.targets|index($name)!=null) and (.fingerprints[$name]!=null)' "$file" >/dev/null || return 1
    if jq -e --arg name "$name" 'any(.intents[]?; .name==$name)' "$file" >/dev/null; then
        [ "${C1609_RESUME_VALIDATED:-0}" = 1 ] &&
            jq -e --arg name "$name" 'any(.intents[]?; .name==$name and .result=="pending")' "$file" >/dev/null
        return $?
    fi
    jq --arg name "$name" '.intents=((.intents // []) + [{name:$name,intent:"remove",result:"pending"}])' "$file" |
        c1609_persist "$file"
}

c1609_target_result() {
    local name="$1" result="$2" file
    file="$(c1609_retirement_root)/receipt.json"
    c1609_custody "$file" file || return 1
    case "$result" in removed|removed-observed|alreadyAbsent) ;; *) return 1 ;; esac
    if jq -e --arg name "$name" 'any(.effects[]?; .name==$name)' "$file" >/dev/null; then
        jq -e --arg name "$name" --arg result "$result" 'any(.effects[]?; .name==$name and .result==$result)' "$file" >/dev/null
        return $?
    fi
    if [ "$result" != alreadyAbsent ]; then
        jq -e --arg name "$name" 'any(.intents[]?; .name==$name and .result=="pending")' "$file" >/dev/null || return 1
    else
        jq -e --arg name "$name" '.fingerprints[$name]==null' "$file" >/dev/null || return 1
    fi
    jq --arg name "$name" --arg result "$result" '
        .intents=((.intents // [])|map(if .name==$name then .result=$result else . end)) |
        .effects=((.effects // []) + [{name:$name,result:$result}])' "$file" | c1609_persist "$file"
}

c1609_target_absent() {
    local name="$1" file
    file="$(c1609_retirement_root)/receipt.json"
    c1609_custody "$file" file || return 1
    # An earlier result is retained verbatim; absence does not invent a second effect.
    if jq -e --arg name "$name" 'any(.effects[]?; .name==$name)' "$file" >/dev/null; then return 0; fi
    c1609_target_result "$name" alreadyAbsent
}

# Successful temp deletion is Completed. Applying with no closure still blocks deploy.
c1609_mark_completed() {
    local root file tmp
    root="$(c1609_retirement_root)"
    file="$root/receipt.json"
    if [ ! -f "$file" ] || [ -L "$file" ] || [ -L "$root" ]; then
        return 0
    fi
    jq -e '. as $record | .state=="Applying" and .consumed==true and
        all(.intents[]?; .result!="pending") and all(.targets[]; . as $name |
        any($record.effects[]?; .name==$name and (.result=="removed" or .result=="removed-observed" or .result=="alreadyAbsent")))' "$file" >/dev/null || return 1
    jq '.state="Completed" | .consumed=true | .owner=null' "$file" | c1609_persist "$file"
}

# Canonical protected records are the only inputs to Close. A duplicate key,
# linked file/ancestor, writable custody or incomplete document is unknown.
c1609_read_canonical() {
    local file="$1" body
    c1609_custody "$file" file || return 1
    [ "$(stat -c %s -- "$file")" -le 1048576 ] || return 1
    [ "$(readlink -e -- "$file")" = "$file" ] || return 1
    body="$(jq -cS -s 'if length==1 then .[0] else error("record") end' "$file")" || return 1
    [ "$(cat -- "$file")" = "$body" ] || return 1
    printf '%s\n' "$body"
}

c1609_lifecycle_valid() {
    local file="$1"
    c1609_read_canonical "$file" >/dev/null || return 1
    jq -e --arg op "$C1008_OPERATION" '
      ((.schema==1 and keys==["active","children","complete","daemon","nonce","operationId","owner","readyPublished","schema"]) or
       (.schema==2 and keys==["active","children","complete","daemon","nonce","operationId","owner","phase","readyPublished","schema"] and
        (.phase=="Preview" or .phase=="Apply"))) and
      .operationId==$op and (.active|type)=="boolean" and (.complete|type)=="boolean" and (.readyPublished|type)=="boolean" and
      (.daemon|type)=="string" and .daemon!="" and (.nonce|test("^[0-9a-f]{32}$")) and
      (.owner|keys)==["pid","startTicks"] and (.owner.pid|type)=="number" and
      .owner.pid>0 and .owner.pid==(.owner.pid|floor) and (.owner.startTicks|type)=="string" and
      (.owner.startTicks|test("^[0-9]+$")) and (.children|type)=="array" and
      ([.children[].name]|length)==([.children[].name]|unique|length) and
      all(.children[]; keys==["joined","label","name"] and (.joined|type)=="boolean" and
        (.label|test("^"+$op+":[0-9a-f]{16}$")) and .name==("c1008-preview-"+(.label|sub(":";"-"))))
      ' "$file" >/dev/null
}

c1609_phase_refusal() {
    local reason="${1:-lifecycle-active}" recovery=new-operation file
    file="$(c1609_retirement_root)/receipt.json"
    if c1609_read_canonical "$file" >/dev/null 2>&1 &&
        jq -e --arg op "$C1008_OPERATION" '.operationId==$op and .consumed==true and
          (.state=="Applying" or .state=="PartialRefused")' "$file" >/dev/null; then
        recovery=-Close
    fi
    printf 'reason=%s recovery=%s\n' "$reason" "$recovery"
}

# A consumed receipt proves Apply started, but cannot identify the lifecycle
# that started it. New records name their phase. Legacy records must have the
# protected Apply admission bound to that exact lifecycle nonce and Preview.
# This is admission only; prepare_resume still validates the full receipt and
# every original volume incarnation before any effect is allowed.
c1609_require_resume_phase() {
    local root file phase nonce admission preview digest
    root="$(c1609_retirement_root)"; file="$root/receipt.json"; phase="$root/lifecycle.json"
    jq -e --arg op "$C1008_OPERATION" --arg project "$C1008_PROJECT" --slurpfile phase "$phase" '
      .schema==2 and .policyVersion==1 and .operationId==$op and .project==$project and
      .consumed==true and .owner==null and
      (.state=="Applying" or .state=="PartialRefused" or .state=="Refused" or .state=="Completed") and
      .daemon==$phase[0].daemon and $phase[0].readyPublished==true' "$file" >/dev/null || return 1
    if jq -e '.schema==2' "$phase" >/dev/null; then
        jq -e '.phase=="Apply"' "$phase" >/dev/null
        return $?
    fi
    nonce="$(jq -r .nonce "$phase")"
    admission="$root/admission-$nonce.json"
    c1609_read_canonical "$admission" >/dev/null || return 1
    nonce="$(jq -er '.phaseNonce|select(type=="string" and test("^[0-9a-f]{32}$"))' "$file")" || return 1
    preview="$root/preview-$nonce.json"
    c1609_read_canonical "$preview" >/dev/null || return 1
    digest="$(sha256sum "$preview" | cut -d' ' -f1)" || return 1
    jq -e --arg op "$C1008_OPERATION" --arg digest "$digest" --slurpfile phase "$phase" '
      keys==["admittedMonotonicMs","admittedUnix","operationId","phase","phaseNonce","previewDigest","schema"] and
      .schema==1 and .phase=="Apply" and .operationId==$op and .phaseNonce==$phase[0].nonce and
      .previewDigest==$digest and (.admittedUnix|type)=="number" and
      (.admittedMonotonicMs|type)=="number"' "$admission" >/dev/null
}

# Direct admission sees the publisher's lifecycle. Apply's own phase_begin is
# active, so it is admitted only when this process archived an inactive predecessor.
c1609_require_finished_phase() {
    local root file prior
    root="$(c1609_retirement_root)"
    file="$root/lifecycle.json"
    if [ ! -e "$file" ] && [ ! -L "$file" ]; then
        c1609_phase_refusal lifecycle-missing
        return 1
    fi
    c1609_lifecycle_valid "$file" || return 1
    if jq -e '.active==false and .complete==true and all(.children[];.joined==true)' "$file" >/dev/null; then
        return 0
    fi
    [ "${C1609_PHASE_PID:-}" = "$BASHPID" ] || { printf 'reason=lifecycle-active recovery=new-operation\n'; return 1; }
    [ "$(jq -r .nonce "$file")" = "${C1609_PHASE_NONCE:-}" ] || { printf 'reason=lifecycle-active recovery=new-operation\n'; return 1; }
    prior="${C1609_PHASE_PRIOR_NONCE:-}"
    [[ "$prior" =~ ^[0-9a-f]{32}$ ]] || { printf 'reason=lifecycle-active recovery=new-operation\n'; return 1; }
    c1609_lifecycle_valid "$root/lifecycle-$prior.json" || return 1
    jq -e '.active==false and .complete==true and all(.children[];.joined==true)' \
        "$root/lifecycle-$prior.json" >/dev/null || { printf 'reason=lifecycle-active recovery=new-operation\n'; return 1; }
}

# Start ticks of one live process. Exit 0 leaves them in c1609_proc_ticks.
# Exit 2 means the process is absent, including when it disappears between the
# presence test and the read. Exit 1 means the process is still present and the
# read failed. Call it directly: a command substitution would hide the presence
# checks from the caller. Tests replace c1609_proc_present and
# c1609_proc_read_start_ticks after source.
c1609_proc_present() {
    [ -e "/proc/$1" ]
}

c1609_proc_read_start_ticks() {
    awk '{sub(/^.*\) /, ""); print $20}' "/proc/$1/stat" 2>/dev/null
}

c1609_proc_start_ticks() {
    local pid="$1" ticks
    c1609_proc_present "$pid" || return 2
    if ! ticks="$(c1609_proc_read_start_ticks "$pid")"; then
        c1609_proc_present "$pid" || return 2
        return 1
    fi
    c1609_proc_ticks=$ticks
}

# Folder is an operation id or "-". Condition is a short token. No journal text.
c1609_clear_refuse() {
    local folder="$1" condition="$2"
    [[ "$folder" =~ ^c1008[0-9a-f]{32}$ ]] || folder=-
    [[ "$condition" =~ ^[A-Za-z][A-Za-z0-9-]{0,63}$ ]] || condition=unspecified
    printf 'retirement-refusal folder=%s condition=%s\n' "$folder" "$condition" >&2
    return 1
}

c1609_phase_begin() {
    local root daemon nonce pid ticks previous_pid previous_ticks observed prior_nonce phase=Apply issued=false
    root="$(c1609_retirement_root)"
    # Drop any earlier authorization. A refusal below must not leave it set.
    C1609_PHASE_PRIOR_NONCE=
    c1609_custody "$SERVER2_ROOT" dir || return 1
    [ ! -L "$SERVER2_ROOT/retirement" ] && [ ! -L "$root" ] || return 1
    (umask 077; mkdir -p -- "$root") || return 1
    c1609_custody "$root" dir || return 1
    [ ! -e "$root/closure.json" ] && [ ! -L "$root/closure.json" ] &&
        [ ! -e "$root/close-pending.json" ] && [ ! -L "$root/close-pending.json" ] || return 1
    if [ -e "$root/lifecycle.json" ] || [ -L "$root/lifecycle.json" ]; then
        c1609_lifecycle_valid "$root/lifecycle.json" || { c1609_phase_refusal lifecycle-invalid; return 1; }
        # An unfinished Preview or unconsumed Ready is never reusable, even
        # after its owner dies. Only explicit Resume of an already-started Apply
        # may pass an active predecessor. Inactive Resume keeps the same guard.
        if jq -e '.active==true' "$root/lifecycle.json" >/dev/null || [ "${C1008_RESUME:-0}" = 1 ]; then
            [ "${C1008_RESUME:-0}" = 1 ] && [ "${C1008_DRY_RUN:-0}" != 1 ] &&
                c1609_read_canonical "$root/receipt.json" >/dev/null &&
                c1609_require_resume_phase || { c1609_phase_refusal; return 1; }
        fi
        jq -e '.complete==true and all(.children[];.joined==true)' "$root/lifecycle.json" >/dev/null || { c1609_phase_refusal; return 1; }
        previous_pid="$(jq -r .owner.pid "$root/lifecycle.json")"
        previous_ticks="$(jq -r .owner.startTicks "$root/lifecycle.json")"
        if c1609_proc_start_ticks "$previous_pid"; then
            observed=$c1609_proc_ticks
            [[ "$observed" =~ ^[0-9]+$ ]] && [ "$observed" != "$previous_ticks" ] || { c1609_phase_refusal; return 1; }
        else
            [ "$?" = 2 ] || return 1
        fi
        issued="$(jq -r .readyPublished "$root/lifecycle.json")"
        prior_nonce="$(jq -r .nonce "$root/lifecycle.json")"
        if [ ! -e "$root/lifecycle-$prior_nonce.json" ]; then
            cat -- "$root/lifecycle.json" | c1609_persist "$root/lifecycle-$prior_nonce.json" || return 1
        fi
        C1609_PHASE_PRIOR_NONCE="$prior_nonce"
    elif [ "${C1008_RESUME:-0}" = 1 ] || [ -e "$root/receipt.json" ] || [ -L "$root/receipt.json" ]; then
        c1609_phase_refusal lifecycle-missing
        return 1
    fi
    [ ! -e "$root/receipt.json" ] && [ ! -L "$root/receipt.json" ] || issued=true
    daemon="$(docker info --format '{{.ID}}')" || return 1
    [ -n "$daemon" ] && [[ "$daemon" != *[$'\n\r\t']* ]] || return 1
    pid="$BASHPID"
    ticks="$(awk '{ sub(/^.*\) /, ""); print $20 }' "/proc/$pid/stat")" || return 1
    [[ "$ticks" =~ ^[0-9]+$ ]] || return 1
    nonce="$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')" || return 1
    [[ "$nonce" =~ ^[0-9a-f]{32}$ ]] || return 1
    [ "${C1008_DRY_RUN:-0}" != 1 ] || phase=Preview
    jq -cnS --arg op "$C1008_OPERATION" --arg phase "$phase" --arg daemon "$daemon" --arg ticks "$ticks" --arg nonce "$nonce" --argjson pid "$pid" --argjson issued "$issued" \
      '{schema:2,phase:$phase,operationId:$op,daemon:$daemon,nonce:$nonce,owner:{pid:$pid,startTicks:$ticks},active:true,complete:true,readyPublished:$issued,children:[]}' |
      c1609_persist "$root/lifecycle.json" || return 1
    C1609_PHASE_ROOT="$root"
    C1609_PHASE_PID="$pid"
    C1609_PHASE_NONCE="$nonce"
}

c1609_phase_helper() {
    [ -n "${C1609_PHASE_ROOT:-}" ] || return 0
    local name="$1" label="$2" file="$C1609_PHASE_ROOT/lifecycle.json"
    c1609_lifecycle_valid "$file" || return 1
    jq --arg name "$name" --arg label "$label" '.children += [{name:$name,label:$label,joined:false}]' "$file" |
      c1609_persist "$file"
}

c1609_phase_helpers_joined() {
    [ -n "${C1609_PHASE_ROOT:-}" ] || return 0
    local file="$C1609_PHASE_ROOT/lifecycle.json" name raw code
    c1609_lifecycle_valid "$file" || return 1
    while IFS= read -r name; do
        code=0; raw="$(docker inspect "$name" 2>&1)" || code=$?
        [ "$code" = 1 ] && { [[ "${raw,,}" == *'no such object:'* ]] || [[ "${raw,,}" == *'no such container:'* ]]; } || return 1
    done < <(jq -r '.children[]|select(.joined==false)|.name' "$file")
    jq '.children|=map(.joined=true)' "$file" | c1609_persist "$file"
}

c1609_phase_end() {
    [ -n "${C1609_PHASE_ROOT:-}" ] || return 0
    # If durable revocation failed, never acknowledge a completed/inactive phase.
    [ "${C1609_READY_INVALIDATION_FAILED:-0}" = 0 ] || return 1
    # A command-substitution child cannot publish its still-running parent's join.
    [ "$BASHPID" = "${C1609_PHASE_PID:-}" ] || return 1
    local file="$C1609_PHASE_ROOT/lifecycle.json" nonce
    c1609_lifecycle_valid "$file" || return 1
    jq -e 'all(.children[];.joined==true)' "$file" >/dev/null || return 1
    nonce="$(jq -r .nonce "$file")" || return 1
    [ ! -e "$C1609_PHASE_ROOT/lifecycle-$nonce.json" ] && [ ! -L "$C1609_PHASE_ROOT/lifecycle-$nonce.json" ] || return 1
    jq '.active=false|.complete=true' "$file" | c1609_persist "$C1609_PHASE_ROOT/lifecycle-$nonce.json" || return 1
    cat -- "$C1609_PHASE_ROOT/lifecycle-$nonce.json" | c1609_persist "$file"
}

c1609_close_fail() {
    printf 'TempRetirementCloseRefused: %s\n' "$1" >&2
    return 2
}

# All containers, including exited containers, foreign projects, bind aliases
# and same-operation helpers. Export only a census digest, never raw labels.
c1609_close_census() {
    local receipt="$1" ids id raw snapshot='[]' source mount resolved expected
    ids="$(docker ps -aq --no-trunc)" || return 1
    [ "$(printf '%s\n' "$ids" | sed '/^$/d' | LC_ALL=C sort | uniq -d)" = '' ] || return 1
    while IFS= read -r id; do
        [ -n "$id" ] || continue
        [[ "$id" =~ ^[0-9a-f]{64}$ ]] || return 1
        raw="$(docker inspect "$id")" || return 1
        raw="$(printf '%s' "$raw" | jq -ceS --arg id "$id" '
          if type=="array" and length==1 and .[0].Id==$id and
             (.[0].Config.Labels|type)=="object" and all(.[0].Config.Labels[];type=="string") and
             (.[0].Mounts|type)=="array" and
             (.[0].State.Running|type)=="boolean" and (.[0].State.Status|type)=="string"
          then .[0]|{Id,Config:{Labels:.Config.Labels},State:{Running:.State.Running,Status:.State.Status},
            Mounts:(.Mounts|sort_by(.Destination,.Source,.Type))} else error("census") end')" || return 1
        printf '%s' "$raw" | jq -e --arg op "$C1008_OPERATION" --arg project "$C1008_PROJECT" '
          (.Config.Labels["com.docker.compose.project"]!=$project) and
          ((.Config.Labels["io.antiphon.preview-audit"] // "")|startswith($op+":")|not)' >/dev/null || return 1
        printf '%s' "$raw" | jq -e --slurpfile record "$receipt" '
          all(.Mounts[]; (.Type=="bind" or .Type=="volume" or .Type=="tmpfs") and
            (.Destination|type)=="string" and (.Destination|startswith("/")) and (.RW|type)=="boolean" and
            (if .Type=="volume" then (.Name|type)=="string" and .Name!="" and
               (.Source|type)=="string" and (.Source|startswith("/")) and
               (.Name as $n | ($record[0].targets|index($n))==null)
             elif .Type=="bind" then (.Source|type)=="string" and (.Source|startswith("/")) else true end))' >/dev/null || return 1
        while IFS= read -r source; do
            resolved="$(sudo -n readlink -e -- "$source")" || return 1
            [ -n "$resolved" ] || return 1
            while IFS= read -r mount; do
                [ -n "$mount" ] || return 1
                # The original mount may now be absent. Its protected canonical
                # absolute name still bounds bind aliases into that former tree.
                expected="$(sudo -n readlink -m -- "$mount")" || return 1
                [ "$expected" = "$mount" ] || return 1
                [[ "$resolved/" != "$mount/"* && "$mount/" != "$resolved/"* ]] || return 1
            done < <(jq -r '.fingerprints[]|select(.!=null)|.Mountpoint' "$receipt")
        done < <(printf '%s' "$raw" | jq -r '.Mounts[]|select(.Type=="bind")|.Source')
        snapshot="$(printf '%s' "$snapshot" | jq -c --argjson item "$raw" '.+[$item]')" || return 1
    done <<< "$ids"
    printf '%s' "$snapshot" | jq -cS 'sort_by(.Id)' | sha256sum | cut -d' ' -f1
}

c1609_closure_valid() {
    local dir="$1" prior digest daemon
    local file="$dir/closure.json" C1008_OPERATION="${dir##*/}"
    [ ! -e "$dir/close-pending.json" ] && [ ! -L "$dir/close-pending.json" ] || return 1
    c1609_read_canonical "$file" >/dev/null || return 1
    c1609_read_canonical "$dir/receipt.json" >/dev/null || return 1
    c1609_lifecycle_valid "$dir/lifecycle.json" || return 1
    jq -e '.complete==true and all(.children[];.joined==true)' "$dir/lifecycle.json" >/dev/null || return 1
    prior="$(sha256sum "$dir/receipt.json" | cut -d' ' -f1)" || return 1
    digest="$(jq -cS 'del(.digest)' "$file" | sha256sum | cut -d' ' -f1)" || return 1
    daemon="$(docker info --format '{{.ID}}')" || return 1
    jq -e --arg prior "$prior" --arg digest "$digest" --arg daemon "$daemon" --slurpfile receipt "$dir/receipt.json" '
      keys==["actor","authority","censusDigest","daemon","digest","lifecycleDigest","observedAt","operationId","priorDigest","reason","reconciliations","schema","state","targets","toolingDigest","volumesAbsent"] and
      .schema==2 and .state=="Closed" and .priorDigest==$prior and .digest==$digest and
      .daemon==$daemon and .daemon==$receipt[0].daemon and .operationId==$receipt[0].operationId and
      .targets==$receipt[0].targets and (.volumesAbsent|sort)==(.targets|sort) and
      (.actor|test("^[A-Za-z0-9][A-Za-z0-9._:/@-]{0,255}$")) and
      (.authority|test("^[A-Za-z0-9][A-Za-z0-9._:/@-]{0,255}$")) and
      (.reason|type)=="string" and (.reason|test("\\S")) and
      (.toolingDigest|test("^[0-9a-f]{64}$")) and (.censusDigest|test("^[0-9a-f]{64}$")) and (.lifecycleDigest|test("^[0-9a-f]{64}$")) and
      (.reconciliations|type)=="array" and (.reconciliations|map(.name)|sort)==(.targets|sort) and
      all(.reconciliations[]; . as $o | keys==["name","result"] and
        .result==(if any($receipt[0].intents[]?;.name==$o.name) then "removed-observed" else "unattributed-absence" end))' "$file" >/dev/null || return 1
    [ "$(sha256sum "$dir/lifecycle.json" | cut -d' ' -f1)" = "$(jq -r .lifecycleDigest "$file")" ]
}

# Receipt present: return 1 and leave c1609_clear_reason alone. Receipt-less and
# exempt: return 0. Receipt-less and not exempt: return 2. A live owner sets
# c1609_clear_reason; every other refusal keeps the caller's reason.
c1609_receiptless_preview_exempt() {
    local dir="$1"
    local C1008_OPERATION="${dir##*/}"
    local file="$dir/receipt.json" pid ticks
    if [ -e "$file" ] || [ -L "$file" ]; then
        return 1
    fi
    c1609_lifecycle_valid "$dir/lifecycle.json" || return 2
    jq -e '.complete==true and all(.children[];.joined==true)' "$dir/lifecycle.json" >/dev/null || return 2
    pid="$(jq -r .owner.pid "$dir/lifecycle.json")"
    ticks="$(jq -r .owner.startTicks "$dir/lifecycle.json")"
    if c1609_proc_start_ticks "$pid"; then
        if [ "$c1609_proc_ticks" = "$ticks" ]; then
            c1609_clear_reason=TempRetirementOwnerActive
            return 2
        fi
    else
        [ "$?" = 2 ] || return 2
    fi
    jq -e '.readyPublished==false' "$dir/lifecycle.json" >/dev/null || return 2
    [ ! -e "$dir/closure.json" ] && [ ! -L "$dir/closure.json" ] &&
        [ ! -e "$dir/close-pending.json" ] && [ ! -L "$dir/close-pending.json" ] || return 2
    return 0
}

# Caller holds the same FD-8/FD-9 locks as supported writers through every read,
# fsync and the final reply. This transition has no delete or drain primitive.
c1609_close_host() {
    local expected="$1" actor="$2" authority="$3" reason64="$4"
    local root file phase original preview nonce targets daemon pid ticks observed census again name facts reason body digest entry idempotent=false
    [[ "$C1008_OPERATION" =~ ^c1008[0-9a-f]{32}$ && "$expected" =~ ^[0-9a-f]{64}$ ]] || { c1609_close_fail Context; return 2; }
    [ "$C1008_PROJECT" = antiphon-runner-temp ] || { c1609_close_fail Targets; return 2; }
    [[ "$actor" =~ ^[A-Za-z0-9][A-Za-z0-9._:/@-]{0,255}$ && "$authority" =~ ^[A-Za-z0-9][A-Za-z0-9._:/@-]{0,255}$ ]] || { c1609_close_fail Authority; return 2; }
    reason="$(printf '%s' "$reason64" | base64 -d)" || return 2
    [ "${#reason}" -le 4096 ] && [[ "$reason" =~ [^[:space:]] ]] || { c1609_close_fail ReasonFile; return 2; }
    root="$(c1609_retirement_root)"; file="$root/receipt.json"; phase="$root/lifecycle.json"
    c1609_read_canonical "$file" >/dev/null || { c1609_close_fail JournalUnknown; return 2; }
    [ "$(sha256sum "$file" | cut -d' ' -f1)" = "$expected" ] || { c1609_close_fail DigestMismatch; return 2; }
    c1609_close_receipt_valid "$file" || { c1609_close_fail JournalUnknown; return 2; }
    targets='["antiphon-runner-temp_dind-data","antiphon-runner-temp_runner-state","antiphon-runner-temp_runner-tmp","antiphon-runner-temp_work"]'
    jq -e --arg op "$C1008_OPERATION" --argjson targets "$targets" '
      .schema==2 and .policyVersion==1 and .operationId==$op and .project=="antiphon-runner-temp" and
      (.state|IN("Pending","Ready","Applying","Refused","Partial","PartialRefused","Completed")) and
      (.mode=="scripted" or .mode=="manual") and .owner==null and
      (.targets|sort)==$targets and (.fingerprints|keys)==$targets and
      ((.intents // [])|type)=="array" and ((.effects // [])|type)=="array" and
      ((.intents // [])|map(.name)|unique|length)==((.intents // [])|length) and
      all(.intents[]?; . as $i | keys==["intent","name","result"] and ($targets|index($i.name))!=null and
        .intent=="remove" and (.result|IN("pending","removed","removed-observed"))) and
      all(.effects[]?; . as $e | keys==["name","result"] and ($targets|index($e.name))!=null and
        (.result|IN("removed","removed-observed","alreadyAbsent")))' "$file" >/dev/null || { c1609_close_fail JournalUnknown; return 2; }
    nonce="$(jq -er '.phaseNonce|select(test("^[0-9a-f]{32}$"))' "$file")" || return 2
    preview="$root/preview-$nonce.json"
    c1609_read_canonical "$preview" >/dev/null || return 2
    c1609_close_receipt_valid "$preview" || return 2
    jq -e '.state=="Ready" and .consumed==false' "$preview" >/dev/null || return 2
    jq -e --slurpfile preview "$preview" '
      del(.state,.consumed,.owner,.intents,.effects,.applyAttestation,.applyAuthority)==($preview[0]|del(.state,.consumed))' "$file" >/dev/null || return 2
    daemon="$(docker info --format '{{.ID}}')" || return 2
    [ "$daemon" = "$(jq -r .daemon "$file")" ] || { c1609_close_fail Daemon; return 2; }
    c1609_lifecycle_valid "$phase" || { c1609_close_fail ChildrenUnknown; return 2; }
    jq -e --arg daemon "$daemon" '.daemon==$daemon and .complete==true and all(.children[];.joined==true)' "$phase" >/dev/null || { c1609_close_fail ChildrenUnknown; return 2; }
    pid="$(jq -r .owner.pid "$phase")"; ticks="$(jq -r .owner.startTicks "$phase")"
    if c1609_proc_start_ticks "$pid"; then
        [ "$c1609_proc_ticks" != "$ticks" ] || { c1609_close_fail OwnerActive; return 2; }
    else
        [ "$?" = 2 ] || return 2
    fi
    # Unknown sibling records cannot be hidden by closing a newer operation.
    for entry in "$SERVER2_ROOT/retirement"/*; do
        [ -e "$entry" ] || { [ ! -L "$entry" ] || return 2; continue; }
        [[ "${entry##*/}" =~ ^c1008[0-9a-f]{32}$ ]] && c1609_custody "$entry" dir || return 2
        local exempt=0
        c1609_receiptless_preview_exempt "$entry" || exempt=$?
        if [ "$exempt" = 0 ]; then
            continue
        fi
        if [ "$exempt" != 1 ]; then
            c1609_close_fail "${c1609_clear_reason:-JournalUnknown}" || return 2
        fi
        c1609_read_canonical "$entry/receipt.json" >/dev/null || return 2
        (local C1008_OPERATION="${entry##*/}"; c1609_close_receipt_valid "$entry/receipt.json") || return 2
    done
    for name in $(printf '%s' "$targets" | jq -r '.[]'); do
        facts="$(c1008_volume "$name")" || { c1609_close_fail CensusUnknown; return 2; }
        [ "$facts" = null ] || { c1609_close_fail "TempVolumesRetained $name"; return 2; }
    done
    census="$(c1609_close_census "$file")" || { c1609_close_fail CensusUnknown; return 2; }
    again="$(c1609_close_census "$file")" || return 2
    [ "$again" = "$census" ] || { c1609_close_fail CensusDrift; return 2; }
    for name in $(printf '%s' "$targets" | jq -r '.[]'); do
        [ "$(c1008_volume "$name")" = null ] || { c1609_close_fail CensusUnknown; return 2; }
    done
    [ "$(sha256sum "$file" | cut -d' ' -f1)" = "$expected" ] || return 2
    if [ -e "$root/closure.json" ] || [ -L "$root/closure.json" ]; then
        # A prior failed fsync keeps close-pending. Re-observe above, validate the
        # exact pending appendix, flush it again, and finish without overwriting it.
        [ -e "$root/close-pending.json" ] || idempotent=true
        c1609_read_canonical "$root/closure.json" >/dev/null || return 2
        jq -e --arg digest "$expected" --arg actor "$actor" --arg authority "$authority" --arg reason "$reason" \
          '.priorDigest==$digest and .actor==$actor and .authority==$authority and .reason==$reason' "$root/closure.json" >/dev/null || return 2
        sync -- "$root/closure.json" && sync -- "$root" || return 2
    else
        observed="$(date -u +%Y-%m-%dT%H:%M:%SZ)" || return 2
        body="$(jq -cnS --arg op "$C1008_OPERATION" --arg prior "$expected" --arg actor "$actor" --arg authority "$authority" \
          --arg reason "$reason" --arg observed "$observed" --arg daemon "$daemon" --arg census "$census" \
          --arg tooling "${C1609_CLOSE_TOOLING_DIGEST:?}" --arg lifecycle "$(sha256sum "$phase" | cut -d' ' -f1)" --slurpfile receipt "$file" \
          '{schema:2,state:"Closed",operationId:$op,priorDigest:$prior,actor:$actor,authority:$authority,reason:$reason,
            observedAt:$observed,daemon:$daemon,censusDigest:$census,lifecycleDigest:$lifecycle,toolingDigest:$tooling,
            targets:$receipt[0].targets,volumesAbsent:$receipt[0].targets,
            reconciliations:[$receipt[0].targets[] as $n|{name:$n,result:(if any($receipt[0].intents[]?;.name==$n) then "removed-observed" else "unattributed-absence" end)}]}')" || return 2
        digest="$(printf '%s\n' "$body" | sha256sum | cut -d' ' -f1)" || return 2
        printf '%s\n' "$body" | c1609_persist "$root/close-pending.json" || return 2
        printf '%s\n' "$body" | jq --arg digest "$digest" '.+{digest:$digest}' | c1609_persist "$root/closure.json" || return 2
    fi
    if [ -e "$root/close-pending.json" ]; then
        c1609_read_canonical "$root/close-pending.json" >/dev/null || return 2
        [ "$(jq -cS 'del(.digest)' "$root/closure.json")" = "$(cat -- "$root/close-pending.json")" ] || return 2
        rm -- "$root/close-pending.json" || return 2
        if ! sync -- "$root"; then
            jq 'del(.digest)' "$root/closure.json" | c1609_persist "$root/close-pending.json" || true
            return 2
        fi
    fi
    c1609_closure_valid "$root" || return 2
    printf 'TempRetirementClosed operation=%s idempotent=%s\n' "$C1008_OPERATION" "$idempotent"
}

c1609_close_receipt_valid() {
    local file="$1"
    jq -e --arg op "$C1008_OPERATION" '
      ["consumed","daemon","fingerprints","image","inventoryDigest","mode","operationId","phaseNonce",
       "policyVersion","project","readyAt","retiredAt","schema","state","targets"] as $base |
      ["owner","intents","effects","attestation","authority","applyAttestation","applyAuthority","acceptedLoss"] as $ledger |
      type=="object" and (($base-keys)|length)==0 and ((keys-($base+$ledger))|length)==0 and
      .schema==2 and .policyVersion==1 and .operationId==$op and .project=="antiphon-runner-temp" and
      (.state|IN("Pending","Ready","Applying","Refused","Partial","PartialRefused","Completed")) and
      (.consumed|type)=="boolean" and (.mode=="scripted" or .mode=="manual") and
      (.image|test("^sha256:[0-9a-f]{64}$")) and (.inventoryDigest|test("^[0-9a-f]{64}$")) and
      (.phaseNonce|test("^[0-9a-f]{32}$")) and (.daemon|type)=="string" and .daemon!="" and
      (.readyAt|type)=="string" and (.retiredAt|type)=="string" and
      (.targets|sort)==["antiphon-runner-temp_dind-data","antiphon-runner-temp_runner-state","antiphon-runner-temp_runner-tmp","antiphon-runner-temp_work"] and
      (.fingerprints|keys)==(.targets|sort) and
      all(.fingerprints|to_entries[]; .key as $name | .value==null or
        (.value|keys)==["CreatedAt","Driver","Labels","Mountpoint","Name","Options","Scope","allLabelsDigest","hostStat","role"] and
        .value.Name==$name and .value.Driver=="local" and .value.Scope=="local" and
        (.value.CreatedAt|type)=="string" and .value.CreatedAt!="" and
        (.value.Mountpoint|type)=="string" and (.value.Mountpoint|startswith("/")) and
        (.value.allLabelsDigest|test("^[0-9a-f]{64}$")) and (.value.hostStat|test("^[0-9]+:[0-9]+:[0-9]{4}-")) and
        .value.role==($name|ltrimstr("antiphon-runner-temp_")) and
        .value.Labels["com.docker.compose.project"]=="antiphon-runner-temp" and
        .value.Labels["com.docker.compose.volume"]==.value.role and
        (.value.Options==null or .value.Options=={})) and
      ((.intents // [])|type)=="array" and ((.effects // [])|type)=="array" and
      (. as $r | all(.effects[]?; . as $e |
        if .result=="alreadyAbsent" then $r.fingerprints[$e.name]==null else
        any($r.intents[]?;.name==$e.name and .result==$e.result) end)) and
      (. as $r | all(.intents[]?; . as $i |
        if .result=="pending" then all($r.effects[]?;.name!=$i.name) else
        any($r.effects[]?;.name==$i.name and .result==$i.result) end)) and
      (if .state=="Completed" then . as $r | .consumed==true and
        all(.targets[];. as $n|any($r.effects[]?;.name==$n)) else true end)
      ' "$file" >/dev/null
}

# Once an operation may have published Ready, a missing journal is unknown.
c1609_phase_preview_issued() {
    [ -n "${C1609_PHASE_ROOT:-}" ] || return 0
    local file="$C1609_PHASE_ROOT/lifecycle.json"
    c1609_lifecycle_valid "$file" || return 1
    jq '.readyPublished=true' "$file" | c1609_persist "$file"
}
