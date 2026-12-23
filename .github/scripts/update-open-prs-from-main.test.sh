#!/usr/bin/env bash
# Tests for .github/scripts/update-open-prs-from-main.sh against throwaway git repositories
# (a bare "origin" and a runner clone) with a stub `gh`. Needs only bash and git.
#   bash .github/scripts/update-open-prs-from-main.test.sh
set -uo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SCRIPT="${HERE}/update-open-prs-from-main.sh"
ROOT="$(mktemp -d)"
trap 'rm -rf "${ROOT}"' EXIT
fails=0 passes=0

ok()   { passes=$((passes+1)); echo "ok   - $1"; }
fail() { fails=$((fails+1)); echo "FAIL - $1"; [[ -n "${2:-}" ]] && echo "       $2"; }
check() { if [[ "$2" == "$3" ]]; then ok "$1"; else fail "$1" "expected '$3', got '$2'"; fi; }
contains() { if [[ "$2" == *"$3"* ]]; then ok "$1"; else fail "$1" "missing '$3' in: $2"; fi; }

export GIT_AUTHOR_NAME=t GIT_AUTHOR_EMAIL=t@t GIT_COMMITTER_NAME=t GIT_COMMITTER_EMAIL=t@t
export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_SYSTEM=/dev/null

# Stub gh: `gh api ...` prints $PRS_FILE; `gh workflow run ...` is logged (exit $GH_RUN_EXIT).
mkdir -p "${ROOT}/bin"
cat > "${ROOT}/bin/gh" <<'STUB'
#!/usr/bin/env bash
case "$1" in
  api) [ -n "${GH_API_FAIL:-}" ] && { echo "boom" >&2; exit 1; }; cat "${PRS_FILE}" ;;
  workflow) echo "$*" >> "${GH_LOG}"; exit "${GH_RUN_EXIT:-0}" ;;
esac
STUB
chmod +x "${ROOT}/bin/gh"
export PATH="${ROOT}/bin:${PATH}"

# new_world: fresh origin with main, plus helpers. Sets ORIGIN, SEED (work clone), RUN (runner clone).
new_world() {
  rm -rf "${ROOT}/w"; mkdir -p "${ROOT}/w"
  ORIGIN="${ROOT}/w/origin.git"; SEED="${ROOT}/w/seed"; RUN="${ROOT}/w/run"
  git init -q --bare -b main "${ORIGIN}"
  git clone -q "${ORIGIN}" "${SEED}" 2>/dev/null
  ( cd "${SEED}" && git checkout -q -b main && echo base > a.txt && echo base > shared.txt && git add . && git commit -qm base && git push -q origin main )
  : > "${ROOT}/w/gh.log"; : > "${ROOT}/w/prs.tsv"
}
# branch_off <name> <file> <content>: branch from main with one commit
branch_off() { ( cd "${SEED}" && git checkout -q -b "$1" main && echo "$3" > "$2" && git add "$2" && git commit -qm "$1" && git push -q origin "$1" && git checkout -q main ); }
# advance_main <file> <content>
advance_main() { ( cd "${SEED}" && git checkout -q main && echo "$2" > "$1" && git add "$1" && git commit -qm "main $2" && git push -q origin main ); }
pr() { printf '%s\t%s\t%s\t%s\t%s\n' "$1" "$2" "${3:-false}" "${4:-Vardy-Party/Test}" "${5:-User}" >> "${ROOT}/w/prs.tsv"; }
tip() { git --git-dir="${ORIGIN}" rev-parse "refs/heads/$1"; }
run_script() {
  rm -rf "${RUN}"; git clone -q "${ORIGIN}" "${RUN}" 2>/dev/null
  ( cd "${RUN}" && PRS_FILE="${ROOT}/w/prs.tsv" GH_LOG="${ROOT}/w/gh.log" GITHUB_REPOSITORY=Vardy-Party/Test \
      GITHUB_STEP_SUMMARY="${ROOT}/w/summary.md" GH_TOKEN=x bash "${SCRIPT}" ) > "${ROOT}/w/out.txt" 2>&1
  RC=$?; OUT="$(cat "${ROOT}/w/out.txt")"
}
parents() { git --git-dir="${ORIGIN}" rev-list --parents -n1 "refs/heads/$1" | wc -w; }
is_ancestor() { git --git-dir="${ORIGIN}" merge-base --is-ancestor "refs/heads/main" "refs/heads/$1" && echo yes || echo no; }

# 1. up to date: nothing pushed, nothing dispatched
new_world; branch_off f1 b.txt one; pr 1 f1
before="$(tip f1)"; run_script
check "up to date: exit 0" "${RC}" 0
check "up to date: branch untouched" "$(tip f1)" "${before}"
contains "up to date: listed" "${OUT}" "up to date"
check "up to date: no CI dispatch" "$(wc -c < "${ROOT}/w/gh.log" | tr -d ' ')" 0

# 2. behind, clean: merge commit pushed (2 parents, main is an ancestor), CI dispatched on that ref
new_world; branch_off f1 b.txt one; advance_main a.txt newer; pr 1 f1; before="$(tip f1)"; run_script
check "clean merge: exit 0" "${RC}" 0
check "clean merge: main is now an ancestor" "$(is_ancestor f1)" yes
check "clean merge: merge commit, not a rebase" "$(parents f1)" 3
check "clean merge: old tip kept as ancestor (no force)" "$(git --git-dir="${ORIGIN}" merge-base --is-ancestor "${before}" refs/heads/f1 && echo yes)" yes
contains "clean merge: CI dispatched on the branch" "$(cat "${ROOT}/w/gh.log")" "workflow run ci.yml --repo Vardy-Party/Test --ref f1"
contains "clean merge: listed as updated" "${OUT}" "updated"

# 3. DISPATCH_CI=false: still merges, no dispatch
new_world; branch_off f1 b.txt one; advance_main a.txt newer; pr 1 f1
DISPATCH_CI=false run_script
check "no dispatch: merged" "$(is_ancestor f1)" yes
check "no dispatch: nothing dispatched" "$(wc -c < "${ROOT}/w/gh.log" | tr -d ' ')" 0

# 4. conflict: branch left exactly as it was, other PRs still updated, run still succeeds
new_world; branch_off bad shared.txt mine; branch_off good b.txt one; advance_main shared.txt theirs
pr 1 bad; pr 2 good; before="$(tip bad)"; run_script
check "conflict: exit 0" "${RC}" 0
check "conflict: branch untouched (no resolve, no force)" "$(tip bad)" "${before}"
contains "conflict: listed with the path" "${OUT}" "shared.txt"
contains "conflict: warning annotation" "${OUT}" "::warning title=PR #1 conflicts"
check "conflict: the other PR is still updated" "$(is_ancestor good)" yes
contains "conflict: CI only for the updated PR" "$(cat "${ROOT}/w/gh.log")" "--ref good"
check "conflict: no CI for the conflicting PR" "$(grep -c -- '--ref bad' "${ROOT}/w/gh.log")" 0

# 5. skips: draft, fork, bot user, bot/* branch are not touched
new_world
for n in d fk bu bot/pin; do branch_off "$n" "$(echo "$n" | tr / _).txt" x; done
advance_main a.txt newer
pr 1 d true; pr 2 fk false Someone/Fork; pr 3 bu false Vardy-Party/Test Bot; pr 4 bot/pin
b1="$(tip d)"; b2="$(tip fk)"; b3="$(tip bu)"; b4="$(tip bot/pin)"; run_script
check "skips: draft untouched" "$(tip d)" "${b1}"
check "skips: fork untouched" "$(tip fk)" "${b2}"
check "skips: bot user untouched" "$(tip bu)" "${b3}"
check "skips: bot branch untouched" "$(tip bot/pin)" "${b4}"
check "skips: nothing dispatched" "$(wc -c < "${ROOT}/w/gh.log" | tr -d ' ')" 0
contains "skips: reasons listed" "${OUT}" "draft"

# 6. push rejected once (branch moved meanwhile): retried and updated
new_world; branch_off f1 b.txt one; advance_main a.txt newer; pr 1 f1
printf '#!/usr/bin/env bash\nif [ ! -f "%s/w/rejected-once" ]; then touch "%s/w/rejected-once"; echo "moved" >&2; exit 1; fi\n' "${ROOT}" "${ROOT}" > "${ORIGIN}/hooks/pre-receive"
chmod +x "${ORIGIN}/hooks/pre-receive"; run_script
check "rejected once: retried and updated" "$(is_ancestor f1)" yes
contains "rejected once: CI dispatched" "$(cat "${ROOT}/w/gh.log")" "--ref f1"

# 7. push always rejected: branch untouched, listed, run still succeeds
new_world; branch_off f1 b.txt one; advance_main a.txt newer; pr 1 f1; before="$(tip f1)"
printf '#!/usr/bin/env bash\necho "moved" >&2\nexit 1\n' > "${ORIGIN}/hooks/pre-receive"; chmod +x "${ORIGIN}/hooks/pre-receive"; run_script
check "rejected twice: run fails" "${RC}" 1
contains "rejected twice: error annotation" "${OUT}" "::error title=Open PRs not updated"
check "rejected twice: branch untouched" "$(tip f1)" "${before}"
contains "rejected twice: listed" "${OUT}" "push rejected"
contains "rejected twice: says it retried" "${OUT}" "retried"
check "rejected twice: no CI dispatch" "$(wc -c < "${ROOT}/w/gh.log" | tr -d ' ')" 0

# 8. CI dispatch fails: the merge stays, the failure is reported, run succeeds
new_world; branch_off f1 b.txt one; advance_main a.txt newer; pr 1 f1
GH_RUN_EXIT=1 run_script
check "dispatch failure: run fails" "${RC}" 1
check "dispatch failure: merge kept" "$(is_ancestor f1)" yes
contains "dispatch failure: reported" "${OUT}" "CI dispatch failed"

# 8b. a merge that fails without a conflict fails the run, after the other PRs were updated
new_world; branch_off good b.txt one
( cd "${SEED}" && git checkout -q --orphan alien && git rm -qrf . && echo x > z.txt && git add z.txt && git commit -qm alien && git push -q origin alien && git checkout -q main )
advance_main a.txt newer; pr 1 alien; pr 2 good; before="$(tip alien)"; run_script
check "merge failure: run fails" "${RC}" 1
contains "merge failure: listed" "${OUT}" "merge failed"
check "merge failure: branch untouched" "$(tip alien)" "${before}"
check "merge failure: the other PR is still updated" "$(is_ancestor good)" yes

# 9. no open PRs
new_world; run_script
contains "no PRs: says so" "${OUT}" "No open pull requests"

# 10. listing the PRs fails: the run fails loudly and touches nothing
new_world; branch_off f1 b.txt one; advance_main a.txt newer; pr 1 f1; before="$(tip f1)"
GH_API_FAIL=1 run_script
if [[ "${RC}" -ne 0 ]]; then ok "api failure: run fails"; else fail "api failure: run fails" "exit ${RC}"; fi
check "api failure: branch untouched" "$(tip f1)" "${before}"
contains "api failure: error annotation" "${OUT}" "Could not list open pull requests"

echo; echo "${passes} passed, ${fails} failed"
[[ ${fails} -eq 0 ]]
