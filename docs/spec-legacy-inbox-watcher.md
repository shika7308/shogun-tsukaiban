# inbox_watcher.sh / watcher_supervisor.sh 仕様整理（専用プログラム設計の下敷き）

**後継プログラム呼称: `shogun-tsukaiban`（使番）** — 殿採用 2026-07-03。伝令配達（mailbox）＋督促（nudge/エスカレーション）＋監察（watcher/supervisor）を担う専用プログラムとして本仕様を置き換える。

作成: 2026-07-03 shogun（殿命による現行実装の棚卸し）
対象: scripts/inbox_watcher.sh (1473行) / scripts/watcher_supervisor.sh (90行)
関連: scripts/inbox_write.sh (書き込み層) / lib/agent_status.sh / lib/cli_adapter.sh / lib/agent_registry.sh

## 全体アーキテクチャ

```
inbox_write.sh ──(flock+append)──▶ queue/inbox/{agent}.yaml
                                        │ ファイル変更
                                        ▼
watcher_supervisor.sh ──(生成/再生成)──▶ inbox_watcher.sh ×エージェント数
                                        │ tmux send-keys
                                        ▼
                                  各エージェント pane（CLI）
```

設計思想:
- メッセージ本体はファイル（確実）、tmux にはごく短い起動シグナル（`inboxN`）だけを流す
- エージェントが自分で inbox を Read して処理する
- 冪等: シグナルが2回届いても未読ゼロなら何もしない

## watcher_supervisor.sh（監督デーモン）

| 項目 | 仕様 |
|---|---|
| 役割 | watcher プロセスの常駐保証（死んだら再生成） |
| ループ | 5秒間隔で全 watcher の生存確認 → 不在なら nohup で起動 |
| エージェント一覧 | lib/agent_registry.sh から取得。pane 番号も registry が解決（pane-base-index / SHOGUN_PANE_BASE 対応） |
| 起動条件 | ①inbox ファイル無ければ `messages: []` で初期化 ②tmux pane が実在する場合のみ起動 ③同一 agent+pane の watcher 既存なら skip ④同一 agent で別 pane の stale watcher がいれば WARN のみ（二重起動防止） |
| CLI 種別 | pane の tmux オプション `@agent_cli` から取得（無ければ codex 扱い） |
| ログ | logs/inbox_watcher_{agent}.log へ追記 |
| テスト | `__SUPERVISOR_TESTING__=1` で関数定義のみロード。`--print-watchers` で spec 一覧出力 |

## inbox_watcher.sh（監視＆配信デーモン）

### 起動と入力
- 引数: `<agent_id> <pane_target> [cli_type]`（cli: claude/codex/copilot/kimi/opencode、既定 claude）
- 監視対象: `queue/inbox/{agent}.yaml`
- ロック: `{inbox}.lock`（flock）＋ `{inbox}.lock.d`（mkdir ロック）の二重。取得失敗は 30 秒(0.1s×300)で諦め安全側へ
- 依存: .venv/bin/python3 + PyYAML（YAML 読み書きは全て Python・tmp+os.replace の原子書き）
- OS 分岐: Linux=inotifywait / macOS=fswatch(+gtimeout)。timeout 不在時は純 bash フォールバック
- claude の場合、起動時に初期 idle フラグを touch（welcome 画面=idle。false-busy デッドロック防止）

### メインループ（イベント駆動＋安全網）
1. 起動時にまず 1 回 process_unread（未読残の回収）
2. `inotifywait -t 30`（modify/close_write）でブロック
   - rc=0: イベント → 即処理
   - rc=1: inode 消失（Claude Code の atomic write=tmp+rename）→ イベント扱い・次ループで新 inode 再監視
   - rc=2: 30 秒タイムアウト（WSL2 inotify 不発の安全網）→ ASW_PROCESS_TIMEOUT=1 なら処理
3. 各処理前に 0.3s ディレイ

### メッセージ分類（get_unread_info・ロック下 Python）
- special（watcher 自身が実行し、読み取り時に即 read:true 化）:
  - `clear_command` → `/clear`
  - `model_switch` → `/model ...`（payload 検証あり）
  - `cli_restart` → `__CLI_RESTART__:` マーカー → switch_cli.sh へ委譲
- normal: それ以外。件数を `inboxN` nudge で通知
- work trigger: `task_assigned`（全員）＋ `report_received`（metsuke のみ）→ 自動コンテキストリセット対象
- report_ids: 未読 report_received の id 一覧（oldest-first・metsuke の per-task /clear 完了検知用・cmd_490 RC-1）

### nudge 送出（send_wakeup）の抑制ゲート（評価順）
1. unread=0 なら拒否（FIX-2）。送出直前にも再カウント（FIX-3）
2. FINAL_ESCALATION_ONLY=1 なら抑制
3. shogun 在席中（pane active＋client attached）は defer（殿の入力保護 FIX-4）
4. エージェント自身の self-watch（自前 inotifywait・claude のみ）検出時は不要
5. busy 中は送らない（Enter 消失防止。claude は Stop hook が拾う）
6. スロットル: 同一件数は 60s（codex は 300s）以内再送しない
7. 送出: C-u 行クリア → nudge → 0.3s → Enter。pane capture で残存確認・最大2回リトライ。codex は前置き "x"（suggestion UI 解除）
8. 失敗しても return 0（set -euo pipefail でデーモンを殺さない）

### busy/idle 判定（agent_is_busy）
- claude: フラグファイル方式 `${IDLE_FLAG_DIR:-/tmp}/shogun_idle_{agent}`（Stop hook が touch・作業開始で消滅）
- 他 CLI: pane 解析（lib/agent_status.sh の agent_is_busy_check）
- /clear 送信後 30 秒は強制 busy（LAST_CLEAR_TS）
- stale-busy 安全網: 未読あり busy が STALE_BUSY_LIMIT(600s) 継続で idle フラグ強制作成
  - タスク YAML `expected_duration`（"20m"/"600s"/"900"）+ STALE_BUSY_BUFFER(300s) まで上限拡張
  - heartbeat `${IDLE_FLAG_DIR:-/tmp}/shogun_heartbeat_{agent}` が HEARTBEAT_STALE(180s) 以内なら生存扱い＝強制 idle しない
  - 注: 単一の長時間ツール呼び出し中は heartbeat 更新不能（PostToolUse 未発火）→ expected_duration 拡張側で救う

### 時間エスカレーション（未読放置・process_unread）
| 経過 | 動作 | 除外/条件 |
|---|---|---|
| 0〜2分 (ESCALATE_PHASE1=120) | 通常 nudge | Phase2 モード時は busy なら抑制（disable_normal_nudge: idle フラグ有=送る） |
| 2〜4分 (ESCALATE_PHASE2=240) | Escape×2＋C-c＋nudge | copilot/kimi のみ。claude/codex/opencode は通常 nudge へ降格。shogun へは常に plain nudge |
| 4分〜 (Phase3) | /clear 送出（ESCALATE_COOLDOWN=300s に1回） | codex は非破壊（nudge のみ・タイマリセット）。shogun/karo/gunshi は恒久抑制（Escape+nudge に降格）。metsuke は RC-2 条件付き許可 |
- busy 中はエスカレーション自体を停止（タイマも進めない。claude は FIRST_UNREAD_SEEN を保持し stale-busy 網に接続、他 CLI はタイマリセット）

### コンテキストリセット（send_context_reset）
- work trigger 初検出時に 1 回だけ送出（NEW_CONTEXT_SENT で重複防止・clear_command 処理済みならスキップ）
- CLI 対応: claude/copilot/kimi=/clear, codex/opencode=/new, 不明=/new（codex-safe）
- shogun/karo/gunshi は自動リセット対象外（コンテキスト破壊防止）。足軽＋metsuke のみ
- リセット後: idle 化を最大 15s（5s×3）ポーリング → startup prompt 送出
  - cli_adapter の get_startup_prompt() 優先。無ければ汎用文（自己識別→task YAML→inbox→context_files→作業完遂）
  - codex は /new 後必須（auto-load 指示なし）。opencode は不要（--agent で auto-load）
- /clear 実送出後の auto-recovery: `[auto-recovery]` 付き task_assigned を inbox へ自動投入
  - 重複ガード（未読の auto-recovery が既在なら skip）
  - task YAML status が cancelled/idle なら skip（家老の意図的キャンセルを尊重。8 秒程度待ってから判定）

### metsuke 逐次 QC（cmd_490 修正・重要）
- 課題: metsuke は report_received 毎に /clear が要る（1 セッション 1QC 規約）が、旧実装は busy→idle 遷移の観測が 30s ティックに依存し、長い QC で NEW_CONTEXT_SENT=1 が永久に残留 → 2 件目以降の /clear が枯渇（本日の QC 滞留の真因 RC-1）
- 修正 RC-1: /clear の契機となった report_received の msg id を METSUKE_TRIGGER_ID に記録。その id が未読集合から消えた（=metsuke が read:true にした=QC 完了）時点で NEW_CONTEXT_SENT をリセット。ティック非依存・QC 中に新 report が来ても誤発火しない（元 id の既読のみが条件）
- 修正 RC-2（フォールバック）: metsuke が Phase3 相当（4 分+）で report_received 滞留かつ NEW_CONTEXT_SENT=1 のままなら /clear を送出（watcher 再起動で METSUKE_TRIGGER_ID 消失時の自己回復）。ガード: ESCALATE_COOLDOWN・殿在席 defer・busy

### 安全ガード（新プログラムでも必須）
- shogun pane へ CLI コマンド注入禁止・Escape エスカレーション禁止（殿の入力破壊防止）
- busy 中の /clear 禁止（多層防御: clear_command 処理と send_cli_command の双方でチェック）
- 送出はすべて timeout 5 tmux send-keys（吊り防止）。テキストと Enter は分離送信（0.3〜1.0s ギャップ）
- /clear と /new は Enter 前 1.0s・送出後 3s 待機
- watcher 本体は決して死なない（全経路 return 0）

### CLI 別差分まとめ
| CLI | コンテキストリセット | /model | Phase2 Escape | 特記 |
|---|---|---|---|---|
| claude | /clear（後に startup prompt） | 対応 | 降格(plain nudge) | idle フラグ＋Stop hook 前提 |
| codex | /new（後に startup prompt 必須） | skip | 降格 | C-c 禁止（CLI 終了する）・nudge スロットル 300s・Phase3 /clear 禁止・suggestion UI 解除の "x" 前置き |
| opencode | /new | skip(再起動のみ) | 降格(Escape=interrupt) | 起動直後 pane 空白時は busy guard 免除 |
| copilot | C-c → `copilot --yolo` 再起動 | skip | あり | |
| kimi | /clear | 対応 | あり | |
- CLI 決定: pane の @agent_cli を毎回再確認（起動引数とドリフト時は pane 値優先）。不明時は codex-safe に倒す

### 可観測性・トグル
- メトリクス: queue/metrics/{agent}_selfwatch.yaml（unread_latency_sec / read_count / bytes_read / estimated_tokens）
- 環境変数: ASW_PHASE(1-3・既定2), ASW_DISABLE_NORMAL_NUDGE, ASW_FINAL_ESCALATION_ONLY, ASW_NO_IDLE_FULL_READ(既定1・timeout ティックで未読0なら全読みスキップ), ASW_DISABLE_ESCALATION, ASW_PROCESS_TIMEOUT, INOTIFY_TIMEOUT(30), ESCALATE_PHASE1/2, ESCALATE_COOLDOWN, STALE_BUSY_LIMIT, HEARTBEAT_STALE, NUDGE_COOLDOWN_SEC(_CODEX/_CLAUDE), IDLE_FLAG_DIR
- テスト: `__INBOX_WATCHER_TESTING__=1` で関数のみロード（bats テストが変数を外部注入）

## 既知の弱点（専用プログラムで解消すべき点）

1. bash+tmux send-keys の脆さ: Enter 消失・TUI 状態依存・sleep によるタイミング調整の山
2. 状態がプロセス内変数のみ → watcher 再起動で METSUKE_TRIGGER_ID / FIRST_UNREAD_SEEN 等が消える（RC-2 で緩和中）。永続 state store が要る
3. YAML 全読みコスト（fast-path 緩和済みだが根本は残る）。件数だけの軽量クエリ or インデックスが要る
4. 書き込み層 inbox_write.sh の重複 append 破損が実際に発生（2026-07-03 gunshi.yaml 同一 msg 222 回・cmd_490 で対処中）→ msg id ベースの冪等 upsert・append の原子性を書き込み層から設計すべき
5. busy 判定が idle フラグ＋heartbeat＋pane 解析＋/clear クールダウンの混成で複雑・CLI 依存
6. supervisor の生存確認が pgrep 文字列マッチ（プロセス名変更に脆い）
7. エスカレーション状態機械が process_unread 内に手続き的に埋没（テスト困難）。明示的な state machine 化を推奨
