#!/usr/bin/env bash
# Merge the base branch (main) into every open, non-draft, same-repo PR branch that is
# behind it. Run by .github/workflows/update-open-prs-from-main.yml from a full,
# DISPOSABLE clone whose origin is this repository, with GH_TOKEN set.
#
# Never rebases, never force-pushes, never resolves a conflict. Every PR is tried and listed
# in the run summary; then the run fails if a merge, push or CI dispatch failed. A conflict
# does not fail the run.
#
# Env
#   BASE         branch whose open PRs are updated (default: main)
#   DISPATCH_CI  true|false (default true): run ci.yml (workflow_dispatch) on each updated head
#   GITHUB_REPOSITORY, GH_TOKEN, GITHUB_STEP_SUMMARY: set by Actions
set -uo pipefail

BASE="${BASE:-main}"
DISPATCH_CI="${DISPATCH_CI:-true}"
REPO="${GITHUB_REPOSITORY:?GITHUB_REPOSITORY is required}"
SUMMARY="${GITHUB_STEP_SUMMARY:-/dev/null}"

git config user.name "github-actions[bot]"
git config user.email "41898282+github-actions[bot]@users.noreply.github.com"

git fetch --quiet origin "+refs/heads/${BASE}:refs/remotes/origin/${BASE}"
base_sha="$(git rev-parse --short "origin/${BASE}")"

rows=()
updated=0 problems=0 skipped=0 errors=0

# PR authors control branch names and git output: keep them out of workflow commands
# and Markdown table cells.
esc_cmd()  { local s="$1"; s="${s//'%'/'%25'}"; s="${s//$'\r'/'%0D'}"; s="${s//$'\n'/'%0A'}"; printf '%s' "${s}"; }
esc_cell() { local s="$1"; s="${s//$'\r'/ }"; s="${s//$'\n'/ }"; s="${s//'|'/'/'}"; s="${s//'`'/\'}"; printf '%s' "${s}"; }
add_row()  { rows+=("| #$1 | \`$(esc_cell "$2")\` | $3 | $4 |"); }

# Fetch, merge, push once. Sets: result (updated|uptodate|conflict|failed|rejected|skipped),
# detail, old_sha, new_sha.
merge_and_push() {
  local ref="$1" conflicts
  result="" detail=""
  git fetch --quiet origin "+refs/heads/${ref}:refs/remotes/origin/${ref}" || { result=skipped; detail="could not fetch the branch"; return; }
  git merge --abort 2>/dev/null || true
  git reset --hard -q && git clean -fdq
  git checkout --quiet --detach "origin/${ref}"
  if git merge-base --is-ancestor "origin/${BASE}" HEAD; then
    result=uptodate; detail="already contains \`${BASE}\`"; return
  fi
  old_sha="$(git rev-parse --short HEAD)"
  if ! merge_out="$(git merge --no-ff --no-edit -m "Merge ${BASE} into ${ref}" "origin/${BASE}" 2>&1)"; then
    conflicts="$(git diff --name-only --diff-filter=U | tr '\n' ' ')"
    git merge --abort 2>/dev/null || git reset --hard -q
    if [[ -n "${conflicts}" ]]; then result=conflict; detail="${conflicts}"
    else result=failed; detail="$(printf '%s' "${merge_out}" | head -n 3)"; fi
    return
  fi
  # Plain push, no --force: refused if the branch moved since the fetch.
  if push_out="$(git push origin "HEAD:refs/heads/${ref}" 2>&1)"; then
    result=updated; new_sha="$(git rev-parse --short HEAD)"
  else
    result=rejected; detail="${push_out##*$'\n'}"
  fi
}

prs="$(gh api --paginate "repos/${REPO}/pulls?state=open&base=${BASE}&per_page=100" \
  --jq '.[] | [.number, .head.ref, .draft, (.head.repo.full_name // ""), .user.type] | @tsv')" \
  || { echo "::error title=Could not list open pull requests::gh api failed; no PR was updated"; exit 1; }

while IFS=$'\t' read -r number ref draft head_repo user_type; do
  [[ -z "${number}" ]] && continue
  if [[ "${draft}" == "true" ]]; then add_row "${number}" "${ref}" skipped draft; skipped=$((skipped+1)); continue; fi
  if [[ "${head_repo}" != "${REPO}" ]]; then add_row "${number}" "${ref}" skipped "fork or deleted head repo"; skipped=$((skipped+1)); continue; fi
  if [[ "${user_type}" == "Bot" || "${ref}" == bot/* ]]; then add_row "${number}" "${ref}" skipped "automation PR"; skipped=$((skipped+1)); continue; fi

  old_sha="" new_sha=""
  merge_and_push "${ref}"
  if [[ "${result}" == "rejected" ]]; then
    # The branch gained commits while we merged. Re-fetch and merge once more.
    first_reject="${detail}"
    merge_and_push "${ref}"
    [[ "${result}" == "rejected" ]] && detail="${first_reject}; retried: ${detail}"
  fi

  case "${result}" in
    uptodate) add_row "${number}" "${ref}" "up to date" "${detail}"; skipped=$((skipped+1)) ;;
    skipped)  add_row "${number}" "${ref}" skipped "${detail}"; skipped=$((skipped+1)) ;;
    conflict)
      add_row "${number}" "${ref}" "**conflict**" "needs a session: $(esc_cell "${detail}")"
      echo "::warning title=PR #${number} conflicts with ${BASE}::$(esc_cmd "${ref}: ${detail}")"
      problems=$((problems+1)) ;;
    failed)
      add_row "${number}" "${ref}" "**merge failed**" "$(esc_cell "${detail}")"
      echo "::warning title=PR #${number} could not be merged::$(esc_cmd "${ref}")"
      problems=$((problems+1)); errors=$((errors+1)) ;;
    rejected)
      add_row "${number}" "${ref}" "**push rejected**" "$(esc_cell "${detail}")"
      echo "::warning title=PR #${number} push rejected::$(esc_cmd "${ref}")"
      problems=$((problems+1)); errors=$((errors+1)) ;;
    updated)
      ci_note="CI dispatch disabled"
      if [[ "${DISPATCH_CI}" == "true" ]]; then
        if gh workflow run ci.yml --repo "${REPO}" --ref "${ref}" >/dev/null 2>&1; then
          ci_note="CI dispatched"
        else
          ci_note="**CI dispatch failed** (run CI manually)"
          echo "::warning title=PR #${number}::could not dispatch CI on $(esc_cmd "${ref}")"
          problems=$((problems+1)); errors=$((errors+1))
        fi
      fi
      add_row "${number}" "${ref}" updated "\`${old_sha}\` → \`${new_sha}\`; ${ci_note}"
      updated=$((updated+1)) ;;
  esac
done <<< "${prs}"

{
  echo "## Open PRs from \`${BASE}\` (@ \`${base_sha}\`)"
  echo
  echo "updated: ${updated} · needs attention: ${problems} · skipped: ${skipped}"
  echo
  if [[ ${#rows[@]} -eq 0 ]]; then
    echo "No open pull requests target \`${BASE}\`."
  else
    echo "| PR | Branch | Result | Detail |"
    echo "|---|---|---|---|"
    printf '%s\n' "${rows[@]}"
  fi
} | tee -a "${SUMMARY}"

if [[ ${errors} -gt 0 ]]; then
  echo "::error title=Open PRs not updated::${errors} merge, push or CI dispatch failure(s); see the run summary"
  exit 1
fi
exit 0
