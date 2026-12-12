# SrdCompanion のエージェント向けルール

## critical-review（マージのゲート）
- main の Ruleset は、コミットステータス `critical-review`（発行元 GitHub Actions）が success の PR しかマージさせない。発行元が GitHub Actions なので、仕組みの上では他のワークフローからも付けられる。所有者はこれを承知で受け入れ（2026-12-12）、次を禁止している。
- `critical-review` のコミットステータスと、`critical-review-report` のチェックランは、`.github/workflows/critical-review.yml` 以外から付けない・書き換えない（gh api、スクリプト、他のワークフロー、手作業のどれでも）。
- そうするワークフローやステップを追加しない。`statuses: write` や `checks: write` を、critical-review.yml 以外のワークフローに与えない。
- 判定が BLOCK なら、指摘を直して push し、審査をやり直させる。判定を上書きしたり、Ruleset を外したりして通さない。
