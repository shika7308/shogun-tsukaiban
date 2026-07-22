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
| 10 | `cli_restart` special は自動実行せず WARN ログでオペレータに委ねる | 暫定 | switch_cli.sh 委譲の配線が未実装。マイルストーン5以降 |
| 11 | タイムアウト tick でも常に処理を実行（旧 `ASW_PROCESS_TIMEOUT` は opt-in だった） | 意図的改善 | 旧実装は tick 処理が opt-in のため escalation がイベント欠落時に停滞し得た（RC-1 系の構造的弱点 b-3）。常時処理はイベント/状態キー駆動化の方針（inventory ⑪ 分類1-3）に整合。`ASW_PROCESS_TIMEOUT` は無視される |
| 12 | `ASW_NO_IDLE_FULL_READ` は no-op | 恒久（機能消滅） | YAML 全読みコスト削減の fast-path はプロセス内パースでは不要。設定は受理するが挙動に影響しない |
| 13 | `ASW_PHASE <= 1` は「エスカレーション ladder 無効・通常 nudge のみ」と解釈 | 解釈 | 旧実装の ASW_PHASE 段階定義が仕様書に明記されていないため保守的解釈。シャドーで差分が出たら旧実装から逆引きして確定 |
| 14 | startup prompt は claude にも汎用文を送る（cli_adapter は claude=空だが、旧 watcher は空なら汎用文へフォールバックしていた＝実挙動は送信） | 忠実（挙動通り） | 旧実装の実挙動に合わせた。CLAUDE.md 自動読込と重複するが無害 |

## 実装済み（2026-07-22 マイルストーン4）

- ✅ stale-busy 安全網（STALE_BUSY_LIMIT + expected_duration 拡張 + heartbeat 鮮度）
- ✅ コンテキストリセット後の startup prompt 送出（idle 化ポーリング 3×5s → 強行）
- ✅ /clear 実送出後の `[auto-recovery]` task_assigned 自動投入（未読 hint 重複ガード・task status cancelled/idle ガード・8s 待機）
- ✅ metsuke RC-2 フォールバック（Phase3 reset は RC-2 適格時のみ・reset 時に oldest report id へ再ラッチ）
- ✅ トグル配線（ASW_DISABLE_ESCALATION=ladder 停止で通常 nudge 継続・ASW_DISABLE_NORMAL_NUDGE・ASW_PHASE。#11/#12 の例外あり）
- ✅ 起動スクリプト `scripts/start-tsukaiban.sh`（publish-if-stale・tmux window・remain-on-exit + pane-died respawn）

## 未移植（シャドー開始後〜段階3までに判断）

- 非 claude CLI の pane 解析 busy 判定（#2）・self-watch 検出（#3）・copilot 再起動（#9）・cli_restart 自動化（#10）
