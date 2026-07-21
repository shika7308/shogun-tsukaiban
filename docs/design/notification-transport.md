# shogun-tsukaiban: イベント通達方式の設計検討（tmux send-keys 脱却）

## Context

現行 multi-agent-shogun は、エージェント（Claude Code 等の対話型 CLI）を tmux pane で運用し、inbox_watcher.sh が `tmux send-keys` で `inboxN` キー入力を注入して起こしている。問題: ①人間の入力と区別がつかない ②人間の入力中に衝突する ③タイミング依存（Enter 消失・sleep 調整の山）。

検分で確定した事実:
- Claude CLI には keystroke-free 経路が既に2つある: **Stop hook 再給餌**（ターン終了時に未読を `decision:block` で注入）と、その中の **inotifywait 55秒窓**（self-watch の実体）
- **完全 idle の対話型 CLI を起こす手段は stdin（キーストローク）しかない** — send-keys が残る根本理由
- 全 CLI は対話型 TUI 起動。headless 利用は repo 内に皆無。codex/copilot/kimi/opencode は hook が無く send-keys 依存が更に強い

殿の方針: **ハイブリッド寄り**。headless の実現方法と問題点を検討せよ。

## headless 化の実現方法（Claude Code・公式 docs 裏取り済み）

### 方式 A: プロセス毎ターン + --resume（CLI のみで成立・確実）
```
claude -p --output-format json "<最初のタスク>"     → 応答 JSON から session_id を取得
claude -p --resume <session_id> "<次のメッセージ>"  → 同一会話の続き（別プロセス）
```
- **通達 = 新プロセスを1本起動して引数にメッセージを渡すだけ**。キーストローク・busy 判定・タイミング調整が全廃
- セッション実体は `~/.claude/projects/<cwd>/<session_id>.jsonl` に永続化。`/clear` 相当 = 新 session で起動
- hooks（settings.json の SessionStart/Stop/PostToolUse 等）は **-p モードでも発火**。CLAUDE.md 自動ロード・skills も有効
- 権限は `--dangerously-skip-permissions`（現行と同じ）。認証・課金は対話型と同一（サブスク OAuth 流用・API キー不要）
- 制約: **ターン実行中への追加メッセージ注入は不可**（プロセス境界=ターン境界）。中断はプロセス kill のみ

### 方式 B: Agent SDK 常駐セッション（双方向・高機能だが .NET 直結不可）
- TypeScript `@anthropic-ai/claude-agent-sdk` の `query()`/`ClaudeSDKClient` は常駐マルチターン・`interrupt()`（実行中ターンの中断）・hook をコールバックで実装・`canUseTool` 動的権限を提供
- **CLI 単体の `--input-format stream-json` は「常駐 stdin に複数メッセージを流し込む」用途としては非保証**（文書上は single-shot。常駐双方向は SDK の領分）
- **.NET/F# ネイティブ SDK は存在しない**。F# tsukaiban から使うには (a) Node sidecar プロセスを立てて IPC、(b) TS SDK を HTTP ブリッジ化、のいずれか

### 他 CLI
- codex=`codex exec`、opencode=`opencode run` の headless モードあり（機能差は要棚卸し）。copilot/kimi は headless 能力不明 → 当面 TUI+send-keys 残置が現実的

## headless 化の問題点（本題）

| # | 問題 | 深刻度 | 緩和策 |
|---|---|---|---|
| 1 | **観測性の喪失** — TUI transcript が消え、殿が pane を見て状況把握する現行体験が失われる | 高 | stream-json 出力を tsukaiban が整形し、read-only ビューア pane に tail 表示（「見る」は維持可能。「見た目そのまま」は不可） |
| 2 | **介入経路の変化** — pane に直接打ち込む割り込みができない。緊急停止は Escape でなくプロセス kill（CLI）or SDK interrupt() | 高 | 殿の介入は inbox 経由に一本化（もともとの設計思想と整合）。緊急停止 API を tsukaiban に実装 |
| 3 | **ターン実行中の追い越し注入不可**（方式 A） — 対話型なら実行中でも入力欄に積めるが、プロセス毎ターンでは次ターンまで待つ | 中 | 現行も busy 中 nudge は抑制しており実質同等。至急停止だけ kill で対応 |
| 4 | **.NET から SDK が使えない** — 高機能路線（方式 B）は F# tsukaiban に Node sidecar が必要となり構成が複雑化 | 中 | まず方式 A（CLI spawn のみ・F# 完結）で始め、interrupt 等が本当に要る箇所だけ B を検討 |
| 5 | **プロセス起動オーバーヘッド** — ターン毎に spawn+auth チェック（数百 ms〜秒） | 低 | エージェントのターンは分単位ゆえ無視できる規模 |
| 6 | **セッション管理が tsukaiban の責務になる** — session_id 永続化・resume 失敗復旧・compaction/コンテキスト長の監視 | 中 | tsukaiban の状態永続化（既定の設計目標2）に組み込む。session_id は task YAML 側に記録 |
| 7 | **クラッシュの可視性** — TUI なら画面で気づくが headless は静かに死ぬ | 中 | プロセス監視は supervisor の本業。むしろ exit code で確定検知でき、pane 解析より堅牢 |
| 8 | **hook/フラグ契約の再配線** — idle フラグ・heartbeat・stop_hook 再給餌は headless では不要になる一方、移行期は二重系 | 中 | headless 系は「プロセス生存=busy」で busy 判定が自明になり簡素化。移行期のみ両系維持 |
| 9 | **CLI 多様性** — copilot/kimi に headless が無ければ全面移行不可 | 低 | ハイブリッド前提なら問題にならない（実行層は Claude 中心） |
| 10 | **並列数** — 8 並列程度は別 session なら問題なし（要 cwd/session 分離） | 低 | 現行と同じく worktree/agent 毎に cwd 分離済み |

**総括**: 最大の代償は「観測性と介入性」であり、これは指揮層を TUI に残すハイブリッドでほぼ回収できる。実行層（足軽/目付）は殿が直接介入する頻度が低く、通達頻度・自動 /clear 頻度が高い＝**keystroke 問題のコストが最も集中している層**ゆえ、headless 化の便益が最大。

## 【殿裁定 2026-07-03】headless 化は不採用・tmux stdin 伝達を維持

> 「headless 化は使用感の低下が大きい。現行通り tmux 経由で stdin からのメッセージ伝達メインでいい」

上記検討の結論として、**headless 化（方式 A/B とも）は採らない**。観測性・介入性（殿が pane を直接見て・直接打ち込める使用感）が決定打。tsukaiban の通達トランスポートは **tmux 経由の stdin（send-keys 系）を主経路として維持**する。

### この裁定が tsukaiban 要件に与える含意

1. **トランスポートは置き換えず、堅牢化する**: 検討で挙げた send-keys の3課題（人間入力との区別・衝突・タイミング脆弱性）は、tmux 前提のまま tsukaiban 側の実装品質で緩和する方向に確定
   - 人間入力との衝突: 現行 FIX-4（在席 defer）系のガードを要件として正式化・全エージェントへ一般化
   - タイミング脆弱性: sleep 調整でなく pane 状態の観測+リトライを状態機械として実装（既定の設計目標4/5と整合）
2. **keystroke-free 経路（Stop hook 再給餌・inotifywait 窓）は補完として維持**: 既に機能している非注入経路は最大活用し、send-keys は「完全 idle の agent を起こす最終手段」として最小化する現行方針を継承
3. **headless 検討の成果物は保全**: 本ドキュメントの調査結果（-p/--resume/hooks/SDK/並列の裏取り）は将来の再検討用に tsukaiban repo の docs へ保存する価値あり

## 次のアクション

1. 本検討結果（headless 不採用の裁定含む）を `tools/shogun-tsukaiban/docs/design/notification-transport.md` として tsukaiban repo に保存
2. cmd_491（棚卸し）のユニット③(nudge)/⑤(エスカレーション)の要件化に本裁定を正典として反映: 「tmux stdin 維持・衝突ガード一般化・状態機械化」
3. 裁定を memory に記録（以後の cmd 立案で headless 前提を排す）

## Verification

- docs/design/notification-transport.md が tsukaiban repo にコミットされ、cmd_491 の inventory 文書から参照されること
- 以後の tsukaiban 設計文書・subtask に headless 前提が混入しないこと
