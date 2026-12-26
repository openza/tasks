# Sourced. Uses $CLI (the command to test) and prints one RESULT line per situation.
fails=0
step() { if eval "$2" >/tmp/step.out 2>&1; then :; else echo "RESULT FAIL $label: $1"; head -c 600 /tmp/step.out; fails=1; bad=1; fi; }
cli_check() {
  label="$1"; bad=0; tag="check-$RANDOM$RANDOM"
  step "--version" '$CLI --version'
  id="$($CLI task add "$tag" -f json | jq -r .data.id)"
  step "status -f json" '$CLI status -f json | jq -e ".schemaVersion == 2 and .data.channel == \"production\""'
  step "add -f json" '[[ "$id" == task_* ]]'
  step "list -f json" '$CLI task list -f json | jq -e --arg id "$id" "any(.data[]; .id == \$id)"'
  step "list text" '$CLI task list | grep -q "$tag"'
  step "list tsv" '$CLI task list -f tsv | grep -q "$tag"'
  step "search -f json" '$CLI search "$tag" -f json | jq -e --arg id "$id" "any(.data[]; .id == \$id)"'
  step "complete -f json" '$CLI task complete "$id" -f json | jq -e ".data.completed == true"'
  step "gone from open list" '$CLI task list -f json | jq -e --arg id "$id" "all(.data[]; .id != \$id)"'
  step "in completed list" '$CLI task list --view completed -f json | jq -e --arg id "$id" "any(.data[]; .id == \$id)"'
  [ $bad = 0 ] && echo "RESULT PASS $label: version, status, add, list (json, text, tsv), search, complete"
}
has_task() { $CLI task list -f json | jq -e --arg t "$1" 'any(.data[]; .title == $t)' >/dev/null && echo "RESULT PASS $2" || { echo "RESULT FAIL $2"; fails=1; }; }
