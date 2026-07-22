# v1 逸脱リスト

忠実移植方針（[v1-spec.md](v1-spec.md) §1.3）からの意図的な逸脱を記録する。
シャドー運転（§8 段階1）で bash 版との判断差分が出た場合、まずこの表と照合すること。
表にない差分 = 移植バグである。

| # | 逸脱 | 分類 | 根拠 / 解消条件 |
|---|---|---|---|
| 1 | メトリクス YAML（`queue/metrics/*_selfwatch.yaml`）を出力しない | 恒久（機能削除） | 読者ゼロを確認済み（2026-07-22 調査）。必要なら `logs/tsukaiban.jsonl` から集計 |
| 2 | 非 claude CLI の busy 判定が pane 解析でなく idle フラグ | 暫定 | `lib/agent_status.sh` の pane 解析ヒューリスティック未移植。現体制は全 claude のため顕在化しない。codex 足軽再稼働前に移植すること |
| 3 | エージェント self-watch（Stop hook 内 inotifywait 55秒窓）の検出を行わず、nudge 抑制ゲート4は常に開 | 暫定 | 実害は「self-watch 中にも冗長 nudge が飛ぶ」方向（安全側）。シャドー差分として現れる想定。検出方式（プロセス観測 or フラグ）を設計して解消 |
| 4 | Phase3 で karo/gunshi は「Phase2 相当アクションへ降格」と解釈（旧仕様の「Escape+nudge に降格」は CLI 別 Phase2 規則と矛盾しうるため） | 解釈 | claude 運用では両解釈とも plain nudge となり差分なし。copilot/kimi の karo/gunshi でのみ挙動が分かれる。シャドーで確定させる |
| 5 | 人間入力衝突ガード（旧 FIX-4「shogun 在席 defer」）を「対象 pane が attached クライアントの active pane なら defer」に一般化 | 意図的改善（notification-transport.md 裁定 1 で要件化済み） | 旧実装より抑制が広がる方向（安全側）。shogun pane については旧挙動を包含 |
| 6 | 書き込み層のロック（flock + mkdir 二重ロック）を廃止し、スプール（一意名 + atomic rename）+ デーモン単一書き手に置換 | 恒久（v1-spec §3 で設計済み） | 外部から観測可能な挙動（inbox YAML スキーマ・配達）は不変 |
| 7 | watcher 私有状態（エスカレーションタイマ等）が再起動をまたいで保持される | 恒久（設計目標2そのもの） | bash 版は再起動で消えていた。RC-2 は「状態消失時の自己回復」として引き続き実装 |
| 8 | agent 毎ログファイル（`logs/inbox_watcher_{agent}.log`）を廃止し、単一 `logs/tsukaiban.jsonl` + pane stdout に統合 | 恒久（v1-spec §7.2） | 読者ゼロ確認済み |
| 9 | copilot の context reset（C-c → `copilot --yolo` 再起動）は未実装で /clear 送出に簡略化 | 暫定 | copilot は v1 検証対象外 CLI。実機検証時に switch_cli 委譲を実装 |
| 10 | `cli_restart` special は自動実行せず WARN ログでオペレータに委ねる | 暫定 | switch_cli.sh 委譲の配線が未実装。マイルストーン4以降 |

## 未移植（逸脱ではなく未着手 — シャドー開始前に要実装）

- stale-busy 安全網（STALE_BUSY_LIMIT + expected_duration 拡張 + heartbeat 鮮度）
- コンテキストリセット後の startup prompt 送出（claude/codex）と idle 化ポーリング
- /clear 実送出後の `[auto-recovery]` task_assigned 自動投入
- metsuke RC-2 フォールバック /clear の発火配線（純関数 `Metsuke.rc2Eligible` は実装・テスト済み、AgentCycle への接続が未了）
- `ASW_PHASE` / `ASW_DISABLE_NORMAL_NUDGE` / `ASW_PROCESS_TIMEOUT` / `ASW_NO_IDLE_FULL_READ` トグルの配線（設定読取は実装済み）
- shutsujin_departure.sh との統合（publish・tmux pane 起動・respawn hook）
