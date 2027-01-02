# CARD-1609. Spliced into the temp audit body. v1 stays fail-fast when
# C1609_CONTENT_V2 is unset. This file must not contain the audit delimiters.
# The test-output exception waives only origin proof for a clean, standalone
# repository with no remote and only raw Fixture authors and committers.

# V2 binds the complete repository/origin request roster and fetched graph.
c1609_apply_host_proof() {
    local rel url name file bundle line actual wanted created completed started now n=0 ref oid
    local line_re=$'^[0-9a-f]{40}\trefs/[^[:space:]]+$' rule has_head=0
    local credential_re='gh[pousr]_[a-z0-9]{20}|github_pat_[a-z0-9_]{20}'
    local -a headers=()
    local -A seen=()
    rel="$(proof_repo "$audit_repo")"; c1008_rel_safe "$rel" || fail 128 ' reason=proof-repo'
    path_of git --git-dir="$top" remote get-url origin 2>/dev/null || fail 128
    url="$path_out"; c1008_scrub_origin "$url" || fail 128 ' reason=proof-origin'
    [ "$url" = "$c1008_scrubbed" ] || fail 128 ' reason=proof-origin'
    name="$(c1008_proof_name "$rel" "$url")"
    [[ "$name" =~ ^[0-9a-f]{64}$ ]] || fail 128 ' reason=proof-parse'
    file="${C1008_HOST_PROOF:-}/$name"; bundle="$file.bundle"
    [ -f "$file" ] && [ ! -L "$file" ] && [ -r "$file" ] &&
      [ -f "$bundle" ] && [ ! -L "$bundle" ] && [ -r "$bundle" ] || fail 128 ' reason=proof-missing'
    [ "$(stat -c %s -- "$file")" -le 16777216 ] || fail 128 ' reason=proof-parse'
    grep -q $'\r' "$file" && fail 128 ' reason=proof-parse'
    {
        for ((n=0;n<11;n++)); do IFS= read -r line || fail 128 ' reason=proof-parse'; headers+=("$line"); done
    } < "$file"
    [ "${headers[0]}" = 'c1008-host-proof 2' ] &&
      [ "${headers[1]}" = "operation ${C1008_OPERATION:-}" ] &&
      [ "${headers[2]}" = "origin $(c1008_sha256 "$url")" ] &&
      [ "${headers[3]}" = "repo $rel" ] || fail 128 ' reason=proof-binding'
    [[ "${C1609_PROOF_NONCE:-}" =~ ^[0-9a-f]{32}$ ]] &&
      [[ "${C1609_PROOF_INVENTORY:-}" =~ ^[0-9a-f]{64}$ ]] &&
      [ "${headers[5]}" = "nonce $C1609_PROOF_NONCE" ] &&
      [ "${headers[6]}" = "inventory $C1609_PROOF_INVENTORY" ] || fail 128 ' reason=proof-binding'
    created="${headers[4]#created }"; completed="${headers[10]#completed }"; started="${C1008_OPERATION_STARTED:-}"
    [[ "$created" =~ ^(0|[1-9][0-9]{0,11})$ && "$completed" =~ ^(0|[1-9][0-9]{0,11})$ && "$started" =~ ^(0|[1-9][0-9]{0,11})$ ]] || fail 128 ' reason=proof-stale'
    [ "${headers[4]}" = "created $created" ] && [ "${headers[10]}" = "completed $completed" ] || fail 128 ' reason=proof-parse'
    now="$(date -u +%s)" || fail 128 ' reason=proof-stale'
    [ "$created" -ge "$started" ] && [ "$completed" -ge "$created" ] &&
      [ "$((completed-created))" -le 600 ] && [ "$((now-completed))" -ge -60 ] &&
      [ "$((now-completed))" -le 900 ] || fail 128 ' reason=proof-stale'
    wanted="${headers[7]#bundle }"; [[ "$wanted" =~ ^[0-9a-f]{64}$ ]] &&
      [ "${headers[7]}" = "bundle $wanted" ] && [ "$(sha256sum "$bundle" | cut -d' ' -f1)" = "$wanted" ] || fail 128 ' reason=proof-bundle'
    actual="${headers[9]#count }"; [[ "$actual" =~ ^[1-9][0-9]{0,7}$ ]] &&
      [ "${headers[9]}" = "count $actual" ] || fail 128 ' reason=proof-parse'
    : > "$scratch/origin"; n=0
    while IFS= read -r line || [ -n "$line" ]; do
        n=$((n+1)); [ "$n" -gt 11 ] || continue
        ref="${line#*$'\t'}"; oid="${line%%$'\t'*}"
        rule=''
        if ! [[ "$line" =~ $line_re ]]; then rule=format
        else
            case "$ref" in
                refs/heads/?*) has_head=1 ;;
                refs/tags/?*) ;;
                refs/antiphon/salvage/*) c1609_is_origin_salvage_ref "$oid" "$ref" || rule=salvage-object ;;
                *) rule=ref-kind ;;
            esac
        fi
        if [ -z "$rule" ]; then
            if [ -n "${seen[$ref]+x}" ]; then rule=twice
            elif [[ "${ref,,}" =~ $credential_re ]]; then rule=credential-like
            fi
        fi
        # LC_ALL=C, so length counts bytes. Row numbers exclude the eleven proof headers.
        [ -z "$rule" ] || fail 128 " reason=advertisement rule=$rule line=$((n-11)) length=${#line}"
        seen[$ref]=1
        printf '%s\n' "$line" >> "$scratch/origin" || fail 128 ' reason=proof-parse'
    done < "$file"
    [ "$has_head" = 1 ] || fail 128 ' reason=advertisement rule=no-head line=0 length=0'
    [ "$((n-11))" = "$actual" ] || fail 128 ' reason=proof-coverage'
    wanted="${headers[8]#advertisement }"; [[ "$wanted" =~ ^[0-9a-f]{64}$ ]] &&
      [ "${headers[8]}" = "advertisement $wanted" ] && [ "$(sha256sum "$scratch/origin" | cut -d' ' -f1)" = "$wanted" ] || fail 128 ' reason=proof-coverage'
    printf 'C1008_PRIVATE_ORIGIN repo=%s origin=%s originHash=%s proofName=%s\n' "$rel" "$url" "$(c1008_sha256 "$url")" "$name" >> "$scratch/c1609-proof-requests"
}

c1609_verify_host_coverage() {
    [ -n "${C1008_HOST_PROOF:-}" ] || return 0
    [ -f "$scratch/c1609-proof-requests" ] || : > "$scratch/c1609-proof-requests"
    LC_ALL=C sort "$scratch/c1609-proof-requests" > "$scratch/c1609-proof-sorted" || fail 128 ' reason=proof-coverage'
    [ "$(sha256sum "$scratch/c1609-proof-sorted" | cut -d' ' -f1)" = "${C1609_PROOF_INVENTORY:-}" ] || fail 128 ' reason=proof-coverage'
}

c1609_refuse_reason() {
    printf 'audit check=content status=0 repo=%s reason=%s\n' "$(rel_repo "$2")" "$1"
    printf 'RecycleGitAuditUnknown\n'
    exit 2
}

c1609_finding() {
    local role="$1" repo="$2" kind="$3" object_id="$4" commit_id="$5" reason="$6"
    local volume="antiphon-runner-temp_work"
    [ "$role" = tmp ] && volume="antiphon-runner-temp_runner-tmp"
    printf 'C1609_FINDING role=%s repo=%s kind=%s commit=%s reason=%s\n' "$role" "$repo" "$kind" "$commit_id" "$reason"
    repo="${repo//\\/\\\\}"
    repo="${repo//\"/\\\"}"
    printf 'C1609_FINDING_JSON={"schema":2,"volume":"%s","role":"%s","repo":"%s","kind":"%s","objectId":%s,"commitId":%s,"reason":"%s"}\n' \
        "$volume" "$role" "$repo" "$kind" "$object_id" "$commit_id" "$reason"
}

c1609_note_unvisited() {
    local rel="$1"
    c1609_findings_complete=false
    rel="${rel//\\/\\\\}"
    rel="${rel//\"/\\\"}"
    if [ -z "${c1609_unvisited_json:-}" ]; then
        c1609_unvisited_json="\"$rel\""
    else
        c1609_unvisited_json="${c1609_unvisited_json},\"$rel\""
    fi
}

c1609_origin_configured() {
    git --git-dir="$top" config --get remote.origin.url >/dev/null 2>&1
}

# Inventory and the full audit use the same local proof. A configured remote
# always belongs to the normal origin path, including under test-output.
c1609_consider_test_output() {
    local rep="${common_repo[$top]}" status=0 nested oid
    c1609_skip_publication=0
    if [[ "$rep/" == "$root/"* ]]; then
        case "${rep#"$root"/}" in
            .antiphon/test-output/*|*/.antiphon/test-output/*) ;;
            *) return 0 ;;
        esac
    else
        # NightlyFixture.Create("c1545-projects"), RcProjectSelectionTests.Repo.
        # Temp roots are exact. A test-output component anywhere in tmp grants nothing.
        [[ "${rep#"$tmp_root"/}" =~ ^c1545-projects-[0-9a-f]{32}/repository\ with\ spaces$ ]] || return 0
    fi
    git --git-dir="$top" config --includes --get-regexp '^remote\.' >/dev/null 2>&1 || status=$?
    case "$status" in
        0) return 0 ;;
        1) ;;
        *) c1609_refuse_reason remote "$rep" ;;
    esac

    # Discovery walks physical directories only. Require the common directory
    # right here, never a gitfile, a symlink, or a separate bare repository.
    [ "$top" = "$rep/.git" ] && [ -d "$top" ] && [ ! -L "$top" ] || c1609_refuse_reason layout "$rep"
    # FETCH_HEAD has no published objects here. Include every entry as a tip,
    # even if the preceding repository had an advertisement.
    local -a comparisons=() present=()
    : > "$scratch/advertised"
    consider_local
    drain_dirty
    [ ! -e "$top/worktrees" ] && [ ! -e "$top/commondir" ] && [ ! -e "$top/gitdir" ] ||
        c1609_refuse_reason linked "$rep"
    [ ! -e "$top/objects/info/alternates" ] && [ ! -e "$top/BISECT_HEAD" ] && [ ! -e "$top/REBASE_HEAD" ] ||
        c1609_refuse_reason layout "$rep"
    # The fixture waiver also forbids lone HEAD files, links in the admin
    # directory and nested checkouts even in ignored output.
    nested="$(cd "$rep" && find . -xdev \( -name .git ! -path './.git' -o \
        -name HEAD ! -path './.git/HEAD' ! -path './.git/logs/HEAD' -o \
        -type l -path './.git/*' \) -print -quit 2>/dev/null)" || c1609_refuse_reason layout "$rep"
    [ -z "$nested" ] || c1609_refuse_reason layout "$rep"
    [ ! -s "$scratch/tag-tips" ] && [ ! -s "$scratch/tree-tips" ] && [ ! -s "$scratch/blob-tips" ] ||
        c1609_refuse_reason tip-type "$rep"

    # Supply both sides of every reflog and the pseudorefs too. Git can omit
    # them from --all --reflog alone. Never accept a partial walk.
    git --git-dir="$top" log --all --reflog --stdin --no-notes --no-show-signature --no-use-mailmap \
        --format='%an <%ae>%x09%cn <%ce>' < "$scratch/unique" > "$scratch/identities" 2> "$scratch/log-errors" ||
        c1609_refuse_reason history "$rep"
    [ ! -s "$scratch/log-errors" ] && [ -s "$scratch/identities" ] || c1609_refuse_reason history "$rep"
    awk -v id='Fixture <fixture@example.invalid>' '$0 != id "\t" id { exit 1 }' "$scratch/identities" ||
        c1609_refuse_reason author "$rep"
    # Without linked worktrees the last tip from consider_tips is HEAD.
    oid="$(tail -n 1 "$scratch/tips")" || c1609_refuse_reason history "$rep"
    c1609_skip_publication=1
    printf 'disposable-fixture classifier=v1 path=%s commit=%s\n' "$(rel_repo "$rep")" "$oid"
}

c1609_inventory_git_file() {
    local file="$1" value
    [ -e "$file" ] || { [ ! -L "$file" ]; return $?; }
    [ -f "$file" ] && [ ! -L "$file" ] && [ -r "$file" ] || return 2
    [ "$(stat -c %h -- "$file")" = 1 ] || return 2
    value="$(sha256sum < "$file" | cut -d' ' -f1)" || return 2
    printf '%s\0%s\0' "${file#"$top/"}" "$value" >> "$c1609_metadata_roster"
}

# Ordinary names share one stat and one sha256sum. sha256sum escapes a newline,
# carriage return or backslash anywhere in the path, and a leading dash is an
# option, so those stay one by one.
c1609_metadata_ordinary() {
    local rel="${1#"$top"/}" bs=$'\\'
    case "$1" in
        *$'\n'*|*$'\r'*|*"$bs"*) return 1 ;;
    esac
    case "$rel" in
        *$'\n'*|*$'\r'*|*"$bs"*|-*|*/-*) return 1 ;;
    esac
    return 0
}

c1609_inventory_consider() {
    local file="$1" from_walk="$2"
    if [ "$from_walk" = 1 ] && [ -d "$file" ] && [ ! -L "$file" ]; then
        return 0
    fi
    if [ ! -e "$file" ] && [ ! -L "$file" ]; then
        return 0
    fi
    if c1609_metadata_ordinary "$file"; then
        c1609_ordinary+=("$file")
        if [ "${#c1609_ordinary[@]}" -ge 512 ]; then
            c1609_inventory_flush_ordinary || return 2
        fi
        return 0
    fi
    c1609_inventory_flush_ordinary || return 2
    c1609_inventory_git_file "$file" || return 2
}

c1609_inventory_ordinary_fallback() {
    local path
    for path in "${c1609_ordinary[@]}"; do
        # c1609_inventory_git_file returns success when the path is already gone.
        [ -e "$path" ] || return 2
        c1609_inventory_git_file "$path" || return 2
    done
    c1609_ordinary=()
}

c1609_inventory_batch_regular() {
    local file="$1" kind="$2" n=${#c1609_ordinary[@]} i=0 type links size mode name extra
    while true; do
        if [ "$kind" = full ]; then
            IFS= read -r -d '' type || return 1
            IFS= read -r -d '' links || return 1
            IFS= read -r -d '' size || return 1
            IFS= read -r -d '' mode || return 1
            IFS= read -r -d '' name || return 1
            [[ "$size" =~ ^[0-9]+$ && "$mode" =~ ^[0-7]+$ ]] || return 1
        else
            IFS= read -r -d '' type || return 1
            IFS= read -r -d '' links || return 1
            IFS= read -r -d '' name || return 1
        fi
        [ "$name" = "${c1609_ordinary[$i]}" ] || return 1
        case "$type" in
            'regular file'|'regular empty file') ;;
            *) return 1 ;;
        esac
        [ "$links" = 1 ] && [ ! -L "$name" ] && [ -f "$name" ] && [ -r "$name" ] || return 1
        i=$((i + 1))
        if [ "$i" -eq "$n" ]; then
            if IFS= read -r -d '' extra; then
                return 1
            fi
            return 0
        fi
    done < "$file"
    return 1
}

c1609_inventory_flush_ordinary() {
    local n=${#c1609_ordinary[@]} i=0 hash
    [ "$n" -eq 0 ] && return 0
    if ! stat --printf '%F\0%h\0%s\0%a\0%n\0' -- "${c1609_ordinary[@]}" > "$scratch/c1609-meta-stat" 2>/dev/null \
        || ! c1609_inventory_batch_regular "$scratch/c1609-meta-stat" full; then
        c1609_inventory_ordinary_fallback || return 2
        return 0
    fi
    if ! sha256sum -- "${c1609_ordinary[@]}" | cut -d' ' -f1 > "$scratch/c1609-meta-hash"; then
        c1609_inventory_ordinary_fallback || return 2
        return 0
    fi
    if ! stat --printf '%F\0%h\0%n\0' -- "${c1609_ordinary[@]}" > "$scratch/c1609-meta-restat" 2>/dev/null \
        || ! c1609_inventory_batch_regular "$scratch/c1609-meta-restat" short; then
        c1609_inventory_ordinary_fallback || return 2
        return 0
    fi
    while IFS= read -r hash || [ -n "$hash" ]; do
        [[ "$hash" =~ ^[0-9a-f]{64}$ ]] || return 2
        printf '%s\0%s\0' "${c1609_ordinary[$i]#"$top"/}" "$hash" >> "$c1609_metadata_roster" || return 2
        i=$((i + 1))
    done < "$scratch/c1609-meta-hash"
    [ "$i" = "$n" ] || return 2
    c1609_ordinary=()
}

c1609_inventory_git_admin() {
    local admin="$1" name directory file
    local -a c1609_ordinary=()
    for name in HEAD ORIG_HEAD FETCH_HEAD REBASE_HEAD BISECT_HEAD MERGE_AUTOSTASH AUTO_MERGE \
        index config config.worktree packed-refs shallow commondir gitdir; do
        c1609_inventory_consider "$admin/$name" 0 || return 2
    done
    for directory in "$admin/refs" "$admin/logs"; do
        [ -e "$directory" ] || { [ ! -L "$directory" ] || return 2; continue; }
        [ -d "$directory" ] && [ ! -L "$directory" ] || return 2
        find -P "$directory" -mindepth 1 -print0 > "$scratch/c1609-meta-paths" 2>/dev/null || return 2
        sort -z "$scratch/c1609-meta-paths" > "$scratch/c1609-meta-sorted" || return 2
        while IFS= read -r -d '' file; do
            c1609_inventory_consider "$file" 1 || return 2
        done < "$scratch/c1609-meta-sorted"
    done
    c1609_inventory_flush_ordinary || return 2
}

c1609_inventory_git_state() {
    local c1609_metadata_roster="$scratch/c1609-local-metadata" admin value
    : > "$c1609_metadata_roster" || return 2
    c1609_inventory_git_admin "$top" || return 2
    if [ -e "$top/worktrees" ] || [ -L "$top/worktrees" ]; then
        [ -d "$top/worktrees" ] && [ ! -L "$top/worktrees" ] || return 2
        find -P "$top/worktrees" -mindepth 1 -maxdepth 1 -print0 > "$scratch/c1609-meta-admins" 2>/dev/null || return 2
        sort -z "$scratch/c1609-meta-admins" > "$scratch/c1609-meta-admins-sorted" || return 2
        while IFS= read -r -d '' admin; do
            [ -d "$admin" ] && [ ! -L "$admin" ] || return 2
            c1609_inventory_git_admin "$admin" || return 2
        done < "$scratch/c1609-meta-admins-sorted"
    fi
    value="$(sha256sum "$c1609_metadata_roster" | cut -d' ' -f1)" || return 2
    printf 'inventory-local-state=%s common=%s\n' "$value" "$(digest "$top")"
}

c1609_prepare_common() {
    local rep="${common_repo[$top]}"
    c1609_skip_publication=0
    [ "${C1609_CONTENT_V2:-}" = 1 ] || return 0
    c1609_consider_test_output
    # Only Git metadata is hashed. Agent evidence and ignored payloads are never
    # opened by this inventory. Hashes bind reflog sides and linked-admin files
    # as well as the ref/object roster, without exporting their raw bytes.
    c1609_inventory_git_state || refuse_unknown local-inventory 2 "$rep"
    # Hash names as well as OIDs: adding a published ref still changes the local
    # inventory. Remote advertisements are deliberately outside this digest.
    local ref_digest
    git --git-dir="$top" for-each-ref --format='%(refname)%00%(objectname)%00%(objecttype)' \
        > "$scratch/c1609-local-refs" 2>/dev/null || refuse_unknown local-inventory 2 "$rep"
    ref_digest="$(sha256sum "$scratch/c1609-local-refs" | cut -d' ' -f1)" || refuse_unknown local-inventory 2 "$rep"
    printf 'inventory-local-refs=%s common=%s\n' "$ref_digest" "$(digest "$top")" || refuse_unknown local-inventory 2 "$rep"
    if [ "$c1609_skip_publication" = 1 ] || c1609_origin_configured; then
        return 0
    fi
    git --git-dir="$top" rev-list --all 2>/dev/null || true
    c1609_refuse_reason no-remote-unclassified "$rep"
}

# Walk from the proof heads once. A truncated list of unpublished commits
# could look like success. Instead require a complete positive walk. In topo
# order every row must be a head or a parent promised by an earlier row.
c1609_commit_published() {
    local oid
    printf '%s\n' "${comparisons[@]}" > "$scratch/fetch-roots" || fail 2
    { timeout --kill-after=5s 30s "${cmp[@]}" rev-list --topo-order --parents --stdin \
          < "$scratch/fetch-roots" 2>/dev/null && printf 'end\n'; } |
        awk '
            FILENAME == ARGV[1] { if ($2 == "commit") wanted[$1] = 1; next }
            FILENAME == ARGV[2] { need[$1] = 1; next }
            done { exit 1 }
            $0 == "end" { done = 1; next }
            !($1 in need) || length($0) != 41 * NF - 1 || /[^0-9a-f ]/ { exit 1 }
            {
                delete need[$1]
                for (i = 2; i <= NF; i++) {
                    if (length($i) != 40) exit 1
                    need[$i] = 1
                }
                if ($1 in wanted) print $1
            }
            END { if (!done || length(need)) exit 1 }
        ' "$scratch/fetch-types" "$scratch/fetch-roots" - > "$scratch/fetch-published" || fail 2
    while IFS= read -r oid; do published[$oid]=1; done < "$scratch/fetch-published"
}

c1609_object_published() {
    local oid="$1"
    if [ -s "$scratch/advertised" ] && grep -Fxq -- "$oid" "$scratch/advertised"; then
        return 0
    fi
    [ "${#comparisons[@]}" -gt 0 ] || return 1
    printf '%s\n' "${comparisons[@]}" | timeout --kill-after=5s 30s "${cmp[@]}" rev-list --objects --no-object-names --stdin 2>/dev/null \
        | grep -Fxq -- "$oid"
}

c1609_consider_fetch_head() {
    local file="$1" line oid type malformed=0 commits=0 n=0
    local -a entries=() distinct=()
    local -A types=() published=()
    local pattern=$'^([0-9a-f]{40})\t(not-for-merge)?\t'
    [ "${C1609_CONTENT_V2:-}" = 1 ] || { consider_pseudoref "$file" FETCH_HEAD; return 0; }
    audit_check=fetch-head
    [ -f "$file" ] && [ ! -L "$file" ] && [ -r "$file" ] || fail 2
    # Retain the valid prefix so a missing or malformed entry still stops
    # the transcript in exactly the same place, even with duplicate heads.
    while IFS= read -r line || [ -n "$line" ]; do
        [ -n "$line" ] || continue
        [[ "$line" =~ $pattern ]] || { malformed=1; break; }
        oid="${BASH_REMATCH[1]}"
        entries+=("$oid")
        if [ -z "${types[$oid]+x}" ]; then
            distinct+=("$oid")
            types[$oid]=pending
        fi
    done < "$file"

    if [ "${#distinct[@]}" -gt 0 ]; then
        printf '%s\n' "${distinct[@]}" | timeout --kill-after=5s 30s git --git-dir="$top" \
            cat-file --batch-check='%(objectname) %(objecttype)' > "$scratch/fetch-types" 2>/dev/null || fail 2
        while IFS= read -r line; do
            oid="${distinct[n]:-}"
            type="${line#* }"
            [ -n "$oid" ] && [ "$line" = "$oid $type" ] || fail 2
            case "$type" in
                commit) commits=1 ;;
                missing|blob|tree|tag) ;;
                *) fail 2 ;;
            esac
            types[$oid]="$type"
            n=$((n + 1))
        done < "$scratch/fetch-types"
        [ -z "$line" ] && [ "$n" = "${#distinct[@]}" ] || fail 2
        if [ "$commits" = 1 ] && [ "${#comparisons[@]}" -gt 0 ]; then
            c1609_commit_published
        fi
    fi

    # Even published commits remain tips for the independent local graph
    # and final unpublished-work checks.
    for oid in "${entries[@]}"; do
        printf '%s\n' "$oid"
        case "${types[$oid]}" in
            missing) c1609_refuse_reason fetch-head-missing "$audit_repo" ;;
            commit)
                if [ -n "${published[$oid]+x}" ]; then
                    printf 'published-fetch-head %s\n' "$oid"
                fi
                printf '%s\n' "$oid" >> "$scratch/tips" || fail 2
                ;;
            blob|tree|tag)
                if c1609_object_published "$oid"; then
                    printf 'published-fetch-head %s\n' "$oid"
                else
                    printf '%s\n' "$oid" >> "$scratch/tips" || fail 2
                fi
                ;;
        esac
    done
    [ "$malformed" = 0 ] || c1609_refuse_reason fetch-head-malformed "$audit_repo"
}

c1609_emit_side() {
    local role="$1" rel="$2" side="$3"
    [[ "$side" =~ ^[0-9a-f]{40}$ ]] || return 0
    [ "$side" = 0000000000000000000000000000000000000000 ] && return 0
    c1609_finding "$role" "$rel" reflog "\"$side\"" "\"$side\"" reflog
}

c1609_scan_git() {
    local base="$1" role="$2" gitdir repo rel porcelain log old new rest line oid
    [ -d "$base" ] || return 0
    while IFS= read -r -d '' gitdir; do
        case "$gitdir" in
            */.git) repo="${gitdir%/.git}" ;;
            *) continue ;;
        esac
        if [ "$role" = tmp ]; then
            # Never let git -C follow an unverified gitfile. The admin pass
            # proves both pointers and queues the checkout's local checks.
            [ ! -L "$gitdir" ] || refuse_unknown dot-git 0 "$repo"
            if [ -f "$gitdir" ]; then
                tmp_pointers+=("$repo")
                continue
            fi
            [ -d "$gitdir" ] || refuse_unknown dot-git 0 "$repo"
            printf '%s\0' "$gitdir" >> "$scratch/repositories" || fail 2
        fi
        rel="$(rel_repo "$repo")"
        if ! git -C "$repo" rev-parse --verify HEAD >/dev/null 2>&1; then
            c1609_note_unvisited "$rel"
            continue
        fi
        if ! porcelain="$(audit_git_status "$scratch/offender-filters" git -C "$repo" 2>/dev/null)"; then
            c1609_note_unvisited "$rel"
            continue
        fi
        if [ -n "$porcelain" ]; then
            c1609_finding "$role" "$rel" dirty null null dirty
        fi
        if [ -d "$gitdir/logs" ]; then
            while IFS= read -r -d '' log; do
                [ -f "$log" ] && [ -r "$log" ] || { c1609_note_unvisited "$rel"; continue; }
                while IFS=' ' read -r old new rest || [ -n "${old:-}${new:-}" ]; do
                    [ -n "${old:-}" ] || continue
                    c1609_emit_side "$role" "$rel" "${old:-}"
                    c1609_emit_side "$role" "$rel" "${new:-}"
                done < "$log"
            done < <(find "$gitdir/logs" -type f -print0 2>/dev/null || true)
        fi
        if [ -f "$gitdir/FETCH_HEAD" ] && [ ! -L "$gitdir/FETCH_HEAD" ] && [ -r "$gitdir/FETCH_HEAD" ]; then
            while IFS= read -r line || [ -n "$line" ]; do
                [ -n "$line" ] || continue
                oid="${line%%$'\t'*}"
                if [[ "$oid" =~ ^[0-9a-f]{40}$ ]]; then
                    c1609_finding "$role" "$rel" fetch-head "\"$oid\"" "\"$oid\"" fetch-head
                fi
            done < "$gitdir/FETCH_HEAD"
        fi
    done < "$scratch/offender-git"
}

# Claude Code keeps one bash-edit-diff snapshot Git directory per Bash call in the
# runner's /tmp: claude-<uid>/bash-edit-diff/<n>-<n>-<hex16>. It holds one synthetic
# parentless "snapshot" commit on refs/heads/main, with objects borrowed through
# alternates. The cache can also leave just a regular HEAD file. Any sibling
# requires proving the complete snapshot. Neither rule applies under /work.
c1609_tool_snapshot() {
    local role="$1" path="$2" dir rel entry name oid raw size config tree main=0
    local stamp='bash-edit-diff <bash-edit-diff@localhost> 1000000000 +0000' nl=$'\n'
    local -A present=()
    [ "$role" = tmp ] && [ -n "${tmp_root:-}" ] && [ "${path##*/}" = HEAD ] || return 1
    dir="${path%/HEAD}"
    rel="${dir#"$tmp_root"/}"
    [ "$rel" != "$dir" ] || return 1
    [[ "$rel" =~ ^claude-[1-9][0-9]{0,9}/bash-edit-diff/[0-9]{1,20}-[0-9]{1,20}-[0-9a-f]{16}$ ]] || return 1
    for entry in "$tmp_root/${rel%%/*}" "${dir%/*}" "$dir"; do
        [ -d "$entry" ] && [ ! -L "$entry" ] || return 1
    done
    find -P "$dir" -mindepth 1 -maxdepth 1 -print0 > "$scratch/c1609-snapshot" 2>/dev/null || return 1
    while IFS= read -r -d '' entry; do
        name="${entry##*/}"
        case "$name" in
            HEAD|config|config.global|index) [ -f "$entry" ] && [ ! -L "$entry" ] || return 1 ;;
            info|objects|refs) [ -d "$entry" ] && [ ! -L "$entry" ] || return 1 ;;
            *) return 1 ;;
        esac
        present[$name]=1
    done < "$scratch/c1609-snapshot"
    if [ "${#present[@]}" = 1 ] && [ -n "${present[HEAD]+x}" ]; then return 0; fi
    for name in HEAD config objects refs; do [ -n "${present[$name]+x}" ] || return 1; done
    [ "$(stat -c %s -- "$path")" = 21 ] && [ "$(cat -- "$path")" = 'ref: refs/heads/main' ] || return 1
    find -P "$dir/refs" -mindepth 1 -print0 > "$scratch/c1609-snapshot" 2>/dev/null || return 1
    while IFS= read -r -d '' entry; do
        case "${entry#"$dir/"}" in
            refs/heads|refs/tags) [ -d "$entry" ] && [ ! -L "$entry" ] || return 1 ;;
            refs/heads/main) [ -f "$entry" ] && [ ! -L "$entry" ] || return 1; main=1 ;;
            *) return 1 ;;
        esac
    done < "$scratch/c1609-snapshot"
    [ "$main" = 1 ] || return 1
    if [ -n "${present[info]+x}" ]; then
        find -P "$dir/info" -mindepth 1 -print0 > "$scratch/c1609-snapshot" 2>/dev/null || return 1
        while IFS= read -r -d '' entry; do
            case "${entry#"$dir/info/"}" in
                exclude|attributes) [ -f "$entry" ] && [ ! -L "$entry" ] || return 1 ;;
                *) return 1 ;;
            esac
        done < "$scratch/c1609-snapshot"
    fi
    # Read as files: --file follows no include and opens no repository.
    for config in "$dir/config" "$dir/config.global"; do
        [ -f "$config" ] || continue
        git config --file "$config" --name-only --list > "$scratch/c1609-snapshot" 2>/dev/null || return 1
        while IFS= read -r name || [ -n "$name" ]; do
            case "${name,,}" in
                include.*|includeif.*|filter.*|fsmonitor.*|diff.external|core.hookspath|core.sshcommand|core.worktree|protocol.*|remote.*|extensions.*)
                    return 1
                    ;;
            esac
        done < "$scratch/c1609-snapshot"
    done
    [ "$(stat -c %s -- "$dir/refs/heads/main")" = 41 ] || return 1
    oid="$(cat -- "$dir/refs/heads/main")" || return 1
    [[ "$oid" =~ ^[0-9a-f]{40}$ ]] || return 1
    size="$(git --git-dir="$dir" cat-file -s "$oid" 2>/dev/null)" || return 1
    raw="$(git --git-dir="$dir" cat-file commit "$oid" 2>/dev/null; printf x)" || return 1
    raw="${raw%x}"
    [ "${#raw}" = "$size" ] || return 1
    tree="${raw:5:40}"
    [[ "$tree" =~ ^[0-9a-f]{40}$ ]] || return 1
    [ "$raw" = "tree $tree${nl}author $stamp${nl}committer $stamp${nl}${nl}snapshot$nl" ] || return 1
    printf 'disposable-fixture classifier=bash-edit-diff-v1 path=%s commit=%s\n' "$(rel_repo "$dir")" "$oid"
}

c1609_scan_evidence() {
    local base="$1" role="$2" path rel parent dir
    [ -d "$base" ] || return 0
    while IFS= read -r -d '' path; do
        case "$path" in
            */.git|*/.git/*) continue ;;
        esac
        if c1609_tool_snapshot "$role" "$path"; then continue; fi
        if [ "$role" = tmp ]; then
            # A real bare repository accounts for its own pseudorefs and
            # reflogs. Unclassified HEAD files remain blocking evidence.
            parent="${path%/*}"
            while [[ "$parent/" == "$base/"* ]]; do
                if [ -n "${tmp_bare[$parent]+x}" ]; then
                    # A HEAD beside its own objects directory, or beside a
                    # commondir file or link, is another store. The objects
                    # refusal stays unconditional. A commondir is exempt only
                    # at exactly <bare>/worktrees/<id>.
                    dir="${path%/*}"
                    if [ "${path##*/}" = HEAD ] && [ -z "${tmp_bare[$dir]+x}" ]; then
                        if [ ! -L "$dir/objects" ] && [ -d "$dir/objects" ]; then
                            refuse_unknown git-dir-shape 0 "$dir"
                        fi
                        if [ -e "$dir/commondir" ] || [ -L "$dir/commondir" ]; then
                            prefix="$parent/worktrees/"
                            id="$dir"
                            case "$dir" in
                                "$prefix"*) id="${dir:${#prefix}}" ;;
                            esac
                            case "$id" in
                                ""|"$dir"|*/*) refuse_unknown git-dir-shape 0 "$dir" ;;
                            esac
                        fi
                    fi
                    continue 2
                fi
                parent="${parent%/*}"
            done
        fi
        rel="$(rel_repo "$path")"
        c1609_finding "$role" "$rel" evidence null null evidence-name
        [ -n "${c1609_block_reason:-}" ] || c1609_block_reason=evidence-name
    done < "$scratch/offender-evidence"
}

c1609_scan_hooks() {
    local base="$1" role="$2" path base_name
    [ -d "$base" ] || return 0
    while IFS= read -r -d '' path; do
        base_name="${path##*/}"
        case "$base_name" in
            *.sample) continue ;;
        esac
        if [ -f "$path" ] && [ ! -L "$path" ] && [ -x "$path" ]; then
            [ -n "${c1609_block_reason:-}" ] || c1609_block_reason=hook
            c1609_finding "$role" "$(rel_repo "$path")" hook null null hook
        fi
    done < "$scratch/offender-hooks"
}

# Record candidates once. The normal audit deadline and scratch tmpfs bound
# the walk. No child per ordinary file, no depth cutoff or symlink traversal.
c1609_scan_volume() {
    local base="$1" role="$2" path dir
    local -A tmp_bare=()
    local -a roster=( -type l -fprint0 "$scratch/offender-links" )
    if [ "$role" = work ]; then roster=("${work_roster[@]}"); fi
    audit_check=find-repositories
    audit_repo="$base"
    find_repositories "$base" -xdev \
        "${roster[@]}" , \
        \( -name .git -fprint0 "$scratch/offender-git" \) -o \
        \( -type f \( -name HEAD -o -name ORIG_HEAD -o -name FETCH_HEAD -o -name REBASE_HEAD -o -name BISECT_HEAD -o -name MERGE_HEAD \) \
            -fprint0 "$scratch/offender-evidence" \) , \
        \( -type f -path '*/.git/hooks/*' -fprint0 "$scratch/offender-hooks" \)
    if [ "$role" = work ]; then
        check_work_admin || fail $?
    else
        while IFS= read -r -d '' path; do
            case "$path" in */.git/HEAD) continue ;; */HEAD) ;; *) continue ;; esac
            dir="${path%/HEAD}"
            # A regular HEAD under .git, including hooks and refs, uses the work rule.
            # A symlink HEAD is git-dir-layout.
            if [ ! -L "$path" ] && [ -f "$path" ]; then
                case "$path" in */.git/*) admin_head_blocked "$path" ;; esac
            fi
            [ ! -L "$dir/objects" ] && [ -d "$dir/objects" ] &&
                [ ! -L "$dir/refs" ] && [ -d "$dir/refs" ] || continue
            # A nested Git store cannot masquerade as opaque admin data.
            case "$path" in */.git/*) refuse_unknown git-dir-shape 0 "$dir" ;; esac
            if [ ! -L "$dir/config" ] && [ -f "$dir/config" ] &&
                [ "$(git config --file "$dir/config" --bool core.bare 2>/dev/null)" = true ]; then
                tmp_bare[$dir]=1
                printf '%s\0' "$path" >> "$scratch/repositories" || fail 2
            fi
        done < "$scratch/offender-evidence"
        while IFS= read -r -d '' path; do
            case "$path" in */.git/*|*/HEAD) refuse_unknown git-dir-layout 0 "$path" ;; esac
            [ "${#tmp_bare[@]}" -gt 0 ] || continue
            dir="${path%/*}"
            while [[ "$dir/" == "$base/"* ]]; do
                [ -z "${tmp_bare[$dir]+x}" ] || refuse_unknown git-dir-layout 0 "$path"
                dir="${dir%/*}"
            done
        done < "$scratch/offender-links"
    fi
    c1609_scan_git "$base" "$role"
    c1609_scan_evidence "$base" "$role"
    c1609_scan_hooks "$base" "$role"
}

c1609_emit_binding_clock() {
    local boot namespace uptime ignored started
    read -r boot < /proc/sys/kernel/random/boot_id || return 1
    [ -d /proc/self/ns ] && [ -r /proc/self/ns ] && [ -x /proc/self/ns ] || return 1
    if [ -e /proc/self/ns/time ] || [ -L /proc/self/ns/time ]; then
        namespace="$(readlink /proc/self/ns/time)" || return 1
    elif [ ! -e /proc/self/ns/time_for_children ] && [ ! -L /proc/self/ns/time_for_children ]; then
        namespace=global
    else
        return 1
    fi
    read -r uptime ignored < /proc/uptime || return 1
    [[ "$uptime" =~ ^[0-9]+\.[0-9]+$ ]] || return 1
    started="$(awk -v seconds="$uptime" 'BEGIN { printf "%.0f\n", seconds * 1000 }')" || return 1
    printf 'C1609_BINDING_CLOCK boot=%s namespace=%s started=%s\n' "$boot" "$namespace" "$started"
}

c1609_list_offenders() {
    local flag
    [ "${C1609_CONTENT_V2:-}" = 1 ] || return 0
    c1609_findings_complete=true
    c1609_unvisited_json=''
    c1609_block_reason=''
    c1609_scan_volume "$root" work
    if [ -n "${tmp_root:-}" ]; then
        c1609_scan_volume "$tmp_root" tmp
    fi
    flag=true
    [ "$c1609_findings_complete" = true ] || flag=false
    printf 'C1609_FINDINGS_JSON={"schema":2,"complete":%s,"unvisited":[%s]}\n' "$flag" "$c1609_unvisited_json"
}

c1609_finish_blocks() {
    [ "${C1609_CONTENT_V2:-}" = 1 ] || return 0
    c1609_verify_host_coverage
    [ -n "${c1609_block_reason:-}" ] || return 0
    printf 'audit check=content status=0 repo=. reason=%s\n' "$c1609_block_reason"
    printf 'RecycleGitAuditUnknown\n'
    exit 2
}
