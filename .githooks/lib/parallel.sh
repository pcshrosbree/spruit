#!/bin/sh
# Run labelled commands concurrently and print each one's output in order, so the
# output of parallel checks never interleaves.
#
#   . "$SCRIPT_DIR/lib/parallel.sh"
#   par_start "rust" "just rust-fmt-check rust-clippy"
#   par_start "lint" "sh .githooks/lib/repo-check.sh lint"
#   par_wait || exit 1        # prints PASS/FAIL per task; fails if any task failed

_par_dir=""
_par_count=0

# par_start LABEL COMMAND: start COMMAND (a shell command string) in the background.
par_start() {
    if [ -z "$_par_dir" ]; then
        _par_dir=$(mktemp -d) || return 1
        # dash does not run the EXIT trap when a signal kills it, so exit on INT and TERM.
        trap 'rm -rf "$_par_dir"' EXIT
        trap 'exit 130' INT
        trap 'exit 143' TERM
    fi
    _par_count=$((_par_count + 1))
    printf '%s\n' "$1" > "$_par_dir/$_par_count.label"
    (
        _par_rc=0
        sh -c "$2" > "$_par_dir/$_par_count.out" 2>&1 || _par_rc=$?
        echo "$_par_rc" > "$_par_dir/$_par_count.rc"
    ) &
}

# par_wait: wait for every started task, print its result and output, and return 1
# if any task failed.
par_wait() {
    wait
    _par_failed=0
    _par_i=0
    while [ "$_par_i" -lt "$_par_count" ]; do
        _par_i=$((_par_i + 1))
        _par_label=$(cat "$_par_dir/$_par_i.label")
        _par_rc=$(cat "$_par_dir/$_par_i.rc" 2>/dev/null || echo 1)
        if [ "$_par_rc" = "0" ]; then
            echo "--- [$_par_label] PASS ---"
        else
            echo "--- [$_par_label] FAIL (exit $_par_rc) ---"
            _par_failed=1
        fi
        if [ -s "$_par_dir/$_par_i.out" ]; then
            cat "$_par_dir/$_par_i.out"
        fi
        echo ""
    done
    return "$_par_failed"
}
