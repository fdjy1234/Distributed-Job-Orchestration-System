#!/usr/bin/env bash
# Prints what an administrator must know before upgrading to a version: whether the database changes.
# GitHub adds the list of merged pull requests below it.
#
#   scripts/release-notes.sh <version>
set -euo pipefail
cd "$(dirname "$0")/.."

readonly VERSION=$1
readonly GUIDE="https://github.com/fdjy1234/Distributed-Job-Orchestration-System/blob/v$VERSION/docs/SKERPAPI-Release-and-Upgrade.md"
# Release candidates are skipped: production runs the last real release.
previous=$(git describe --tags --abbrev=0 --match 'v*' --exclude '*-*' 2>/dev/null || true)

echo "## 升級前必讀"
if [ -z "$previous" ]; then
  echo "* **資料庫**：第一個正式版本。新安裝請執行 \`docs/sql/jobs_oracle.sql\`；既有資料庫請依開發人員手冊 2.5 確認升級腳本都已執行。"
else
  scripts=$(git diff --name-only "$previous" HEAD -- docs/sql | grep '/upgrade_' || true)
  if [ -n "$scripts" ]; then
    echo "* **資料庫需要升級**（自 $previous 以來）。先備份，停止所有 Console 與 Host 後執行；之後要退回舊版，可能必須還原備份："
    while read -r script; do echo "  * \`$script\`"; done <<< "$scripts"
  elif ! git diff --quiet "$previous" HEAD -- docs/sql/jobs_oracle.sql; then
    echo "* **注意**：\`docs/sql/jobs_oracle.sql\` 自 $previous 以來有變更，但沒有新的升級腳本。升級前請先確認既有資料庫是否需要調整。"
  else
    echo "* **資料庫**：自 $previous 以來沒有變更，可直接升級，也可直接退回 $previous。"
  fi
fi
echo "* 步驟見[發布、升級與退回]($GUIDE)。執行環境需要 ASP.NET Core Runtime 11.0。"
echo "* Docker：在 \`.env\` 設定 \`SKIJOB_VERSION=$VERSION\`。"
