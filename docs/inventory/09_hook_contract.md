# ユニット⑨ hook 契約 棚卸し

対象:
- `scripts/session_start_hook.sh`（multi-agent-shogun repo, 192行）
- `scripts/stop_hook_inbox.sh`（203行）
- `scripts/post_tool_heartbeat.sh`（25行）
- `.claude/settings.json`（hooks 登録部, 46行）

除外: `scripts/user_prompt_submit_hook.py` / `UserPromptSubmit` hook（★殿指示により out-of-scope）

関連: `tests/unit/test_stop_hook.bats`（T-HOOK-001〜010）, `tests/unit/test_idle_flag.bats`（T-001〜T-015b）,
`scripts/test/test_session_start_hook.py`（source×role の全組合せ）, `scripts/inbox_watcher.sh`（④busy検知/⑤エスカレーション/⑪watcher-core, 別ユニット）,
`scripts/agent_status.sh`, `scripts/stop.sh`

棚卸し方針: ★殿訂正により **read-only・文書化のみ**。m-a-s の bash コードは一切変更していない。
テンプレは `01_inbox_write.md` 準拠 + (a-2)呼び出し元・依存 節を追加（②以降で確立された拡張）。

---

## (a) 現行挙動（実 file:line）

### settings.json 登録（`.claude/settings.json:1-46`）

| Hook | コマンド | timeout | file:line |
|---|---|---|---|
| SessionStart | `bash scripts/session_start_hook.sh`（相対パス） | 10s | `:3-13` |
| Stop | `bash /Users/yamanaka/tools/multi-agent-shogun/scripts/stop_hook_inbox.sh`（絶対パス） | 60s | `:14-24` |
| UserPromptSubmit | `python3 scripts/user_prompt_submit_hook.py`（相対パス, out-of-scope） | 15s | `:25-35` |
| PostToolUse | `bash /Users/yamanaka/tools/multi-agent-shogun/scripts/post_tool_heartbeat.sh`（絶対パス） | 未指定（既定値依存） | `:36-45` |

### session_start_hook.sh

| 項目 | 実装箇所 | 挙動 |
|---|---|---|
| stdin 捕捉 | `:29` | hook input JSON (`hook_event_name`, `source`) を先頭で `cat` 捕捉 |
| source 抽出 | `:32-33` | `jq` 優先、失敗時 `grep` フォールバック。両方失敗なら空文字＝安全側（フル復帰）に倒す |
| agent 識別 | `:36-38` | `tmux display-message -t "$TMUX_PANE" -p '#{@agent_id}'`。取得失敗時は空文字 |
| non-multiagent 環境ガード | `:41-43` | `@agent_id` 未設定（個人 Claude Code 等）なら **silent exit 0**（何も注入しない） |
| ログ | `:45-48` | `logs/session_start_hook.log` に `agent_id`/`source` を追記（失敗しても握りつぶし） |
| role別分岐 | `:50-189` | `case "$AGENT_ID"` で shogun/karo/gunshi・metsuke・ashigaru*・その他 の4パターン |
| shogun/karo/gunshi: source分岐 | `:52-130` | `source==clear\|\|compact` → 凝縮リカバリ（`:57-106`, memory graph + task yaml + forbidden_actions inline）。それ以外（startup/resume/解析不能）→ フル Step1-5（`:108-129`, instructions 全読必須） |
| metsuke: source不問フル復帰 | `:132-159` | clear/compact でも **常に** instructions 全読（G1-G9 必須、殿明示 2026-06-17） |
| ashigaru*: source不問軽量手順 | `:160-183` | CLAUDE.md「/clear Recovery」準拠の4ステップ固定。source 分岐なし（常に同じ軽量文面） |
| 未知 agent_id | `:184-188` | フォールバック文面のみ出力 |
| 終了 | `:191` | 常に `exit 0`（`set -uo pipefail` のみ、`set -e` は使わず graceful degrade） |

### stop_hook_inbox.sh

| 項目 | 実装箇所 | 挙動 |
|---|---|---|
| stdin 捕捉 | `:26` | hook input JSON 全体を捕捉（`last_assistant_message`, `stop_hook_active` 等） |
| agent 識別 + stale pane guard | `:29-43` | `__STOP_HOOK_AGENT_ID`（テスト用オーバーライド）優先。次に実 pane と `$TMUX_PANE` を照合し不一致なら **exit 0**（別 agent の pane を継承した stale 環境変数対策） |
| 未識別/shogun ガード | `:46-53` | `agent_id` 空 or `shogun` は即 `exit 0`（shogun は殿の対話 pane・stop hook 対象外） |
| stop_hook_active ループ防止 | `:58-96` | 既にこの hook の block から再開した2周目（`stop_hook_active=true`）は idle flag を touch し、unread が残っていれば即 `exit 0`（無限 block ループ防止）。unread=0 なら `inotifywait --timeout 55` で新着待機してから再チェック |
| last_assistant_message 解析 | `:98-124` | 完了/エラーを正規表現（日英）で検出し、非shogunなら `inbox_write.sh karo` をバックグラウンド起動（`&`, non-blocking） |
| unread チェック本体 | `:126-159` | `grep -c 'read: false'` で件数取得。0件なら idle flag touch → `inotifywait --timeout 55` で待機 → 再チェックし0のままなら `exit 0` |
| idle flag 非削除方針 | `:160-169`（コメント） | unread>0 でも flag は消さない（旧実装は消していたが恒久デッドロックの原因だった、後述 b-1） |
| block JSON 生成 | `:171-202` | `python3 -c` を env var 経由（`__STOP_HOOK_INBOX` 等）で呼び出し、unread先頭5件のサマリを含む `{"decision":"block","reason":...}` を stdout。Python 例外時は f-string フォールバックで最低限の block JSON を保証 |

### post_tool_heartbeat.sh

| 項目 | 実装箇所 | 挙動 |
|---|---|---|
| agent 識別 | `:7-17` | stop_hook_inbox.sh と**同一パターン**（`__STOP_HOOK_AGENT_ID` → stale pane guard → `@agent_id`）とコメントに明記（`:6`） |
| shogun/未識別ガード | `:19,22` | 空 or shogun は `exit 0` |
| heartbeat 更新 | `:24` | `touch "${IDLE_FLAG_DIR:-/tmp}/shogun_heartbeat_${AGENT_ID}"` のみ |
| 既知の限界 | `:2-4`（コメント） | 単一の長時間ツール呼び出し中は完了までこの hook が発火しない＝heartbeat が更新されない。この場合の対応は本 hook の役割外（stale-busy ceiling 側の s1/s2 延長で吸収、後述 a-2） |

---

## (a-2) 呼び出し元・依存

### idle-flag（`/tmp/shogun_idle_${AGENT_ID}`）— ⑨（本ユニット）↔④↔⑤ 三者契約

書き手（write）と読み手（read）が別ユニットに跨る共有ファイルベース契約。**スキーマ定義は本ユニットに一度だけ記述**する。

| 役割 | 主体 | file:line |
|---|---|---|
| 書き手（初期化） | `inbox_watcher.sh`（⑤/⑪, watcher起動時） | `inbox_watcher.sh:54-57`（claude CLI起動直後に idle 初期化。「CLIは起動画面=idle」という前提のfix） |
| 書き手（idle確定） | `stop_hook_inbox.sh`（本ユニット⑨） | `:67`, `:136`（unread=0確定時にtouch） |
| 書き手（stale busy救済） | `inbox_watcher.sh`（⑤, エスカレーション判定） | `:1094`, `:1220`, `:1382`（heartbeat鮮度チェックの結果、5分超stale busyと判定した場合に強制touch） |
| 読み手（nudge抑制判定） | `inbox_watcher.sh`（⑤） `disable_normal_nudge()` | `:225-236`（Phase2+でのみ有効。flagありならnudge抑制せずidle扱い） |
| 読み手（busy判定本体） | `inbox_watcher.sh`（④） `agent_is_busy()`本体は `:809-` 以降、claude分岐は `:827-829` | flagファイル**なし**＝busy、**あり**＝idle。non-claude CLIは pane 解析へフォールバック（`agent_is_busy_check`, a-2下部参照） |
| 読み手兼書き手（クリーンアップ） | `stop.sh`（システム停止スクリプト, 別系統） | `:32-33`（`rm -f /tmp/shogun_idle_*` で全 agent の flag を一括削除。停止/再起動時の状態リセット） |

### heartbeat（`/tmp/shogun_heartbeat_${AGENT_ID}`）— ⑨（本ユニット）↔⑤ 契約

| 役割 | 主体 | file:line |
|---|---|---|
| 書き手 | `post_tool_heartbeat.sh`（本ユニット⑨, PostToolUse hook） | `:24` |
| 読み手 | `inbox_watcher.sh`（⑤エスカレーション） stale-busy ceiling 判定 | `:1210-1227`（heartbeat mtimeが`HEARTBEAT_STALE`未満＝fresh＝生存中と判定し、ceiling超過でもforce-idleをskip。s1/s2延長ロジックの一部） |

### session_start_hook.sh の呼び出し元

- 呼び出し元は `.claude/settings.json` の `SessionStart` hook 登録のみ（`:3-13`）。Claude Code 本体がセッション開始/`/clear`/`/compact`/resume 時に自動起動。
- 出力（stdout の plain text）は Claude Code 本体が `additionalContext` として会話コンテキストへ注入する（公式仕様、本 hook のコメント`:6`に明記）。**本 hook 自身は何も「呼び出す」側ではなく、Claude Code ランタイムに一方向で消費される**（他ユニットのような下流スクリプト呼び出しは無い）。
- ログファイル `logs/session_start_hook.log`（`:45-48`）の読み手は本棚卸し時点で発見できず（デバッグ用途のみ、消費側スクリプトなし）。

### stop_hook_inbox.sh の呼び出し元・呼び出し先

- 呼び出し元: `.claude/settings.json` の `Stop` hook 登録のみ（`:14-24`, 絶対パス指定）。Claude Code 本体がエージェントのターン終了時に自動起動。
- 呼び出し先: `scripts/inbox_write.sh`（`:120-122`, karo通知のバックグラウンド起動）。ユニット①の契約（引数4つ位置指定・自己送信ガード等）にそのまま依存。
- 入力契約: `stop_hook_active`, `last_assistant_message`（Claude Code v2.1.47+ のみ提供、コメント`:98`）という2フィールドに依存。**Claude Code側のスキーマ変更に対する後方互換チェックはコード上に無い**（`.get(..., default)` で握りつぶすのみ）。

### post_tool_heartbeat.sh の呼び出し元

- 呼び出し元: `.claude/settings.json` の `PostToolUse` hook 登録のみ（`:36-45`, 絶対パス指定, timeout未指定）。Claude Code本体が**ツール呼び出し完了ごと**に起動（マルチツールターン中は複数回発火し得る）。
- 下流呼び出し先なし（`touch` のみの副作用）。

### CLI別差分（現体制=全 claude だが要件文書として残す）

- 上記3 hook は **Claude Code の hook 機構**（`.claude/settings.json`）にのみ登録されており、**Claude pane でのみ発火する**。
- ashigaru5/ashigaru6（Codex CLI）は Claude Code hook 対象外。`session_start_hook.sh:21-24` にコメントで明記: Codex環境では `TMUX_PANE` が設定されても `@agent_id` が未設定のため `:41-43` の non-multiagent ガードに掛かり **silent exit**（ログも残らない＝観測不能）。
- Codex等 non-claude CLI は idle-flag 契約に参加せず、`inbox_watcher.sh:832` の `agent_is_busy_check "$PANE_TARGET" "$effective_cli"`（pane文字列解析によるbusy検知, ④の別経路）に完全依存する。heartbeat契約にも同様に非参加（post_tool_heartbeat.shが発火しないため）。
- 現体制（全ashigaruがclaude）ではこの差分は顕在化しないが、Codex足軽を再稼働させる場合、idle-flag/heartbeatベースのstale-busy救済（a-2上記）が一切効かず、pane解析のみに退行する点は tsukaiban 要件として明示しておく必要がある。

---

## (b) 問題点（再現条件）

### b-1. idle flag 消失による恒久busyデッドロック（一次実証済み・修正済み）

修正コミット `da49b0f`（"fix(watcher): prevent idle flag loss causing permanent busy deadlock"）・`71890b4`（"fix(inbox): resolve false-busy deadlock in flag file idle detection"）。
`stop_hook_inbox.sh:160-169` のコメントに経緯が明記されている: 旧実装は unread>0 のときに idle flag を **削除**し、後続の `stop_hook_active=true` 再呼び出しで復元する設計だったが、エージェントが unread を処理した後に2周目の Stop hook が発火しない、または `stop_hook_active` が立たないケースがあると flag が永久に失われ、「agent は実際には idle だが watcher は busy だと誤認しnudgeを送らない」デッドロックに陥っていた。
**修正状況**: 現在は flag を消さない方針に変更済み（`:160-169`）。回帰テストは `test_idle_flag.bats` T-001, T-002, T-006 で該当挙動をカバー。

### b-2. 単一長時間ツール呼び出し中の heartbeat 空白（コメントで明示済み・未解決の設計上の限界）

`post_tool_heartbeat.sh:2-4` に明記の通り、PostToolUse hook は**ツール呼び出し完了時**にのみ発火する。単一のツール呼び出し（例: 長時間の Bash 実行）が `stale_busy_limit`（既定値+bufferの `HEARTBEAT_STALE`）を超えて完了しない場合、heartbeat は更新されず「stale」と判定されうる。
`inbox_watcher.sh:1201-1207` の `expected_duration`（task yamlの `expected_duration` フィールド、Batch Processing Protocol 準拠の宣言）による ceiling 延長（s1/s2）が唯一の救済策であり、**タスクYAMLに `expected_duration` を宣言し忘れると**、単一の長時間ツール呼び出し中に false-stale-busy と誤判定され、force-idle flag が誤って touch される可能性が残る（＝busy中のエージェントに対しnudgeが送られる誤動作）。CLAUDE.mdの「expected_duration 宣言」ルール（Batch Processing Protocol 7項）はこのため運用ルールとして必須化されているが、**hook層自体には宣言漏れを検知する仕組みが無い**。

### b-3. settings.json のパス指定が hook 間で不統一（絶対 vs 相対）

`session_start_hook.sh` と `user_prompt_submit_hook.py` は相対パス（`bash scripts/...`, `python3 scripts/...`）で登録されているのに対し、`stop_hook_inbox.sh` と `post_tool_heartbeat.sh` は絶対パス（`/Users/yamanaka/tools/multi-agent-shogun/scripts/...`）で登録されている。
`git log`（`c7fe93c "fix: use absolute path for stop_hook_inbox.sh in settings.json"`）によれば、この絶対パス化は **Claude Code の作業ディレクトリが常に repo root とは限らない**ことに起因する意図的な修正だったと推測されるが、`session_start_hook.sh` 側は同種の修正が入っていない。カレントディレクトリが repo root でない状態でセッションが開始された場合（例: worktree 内の別パスからの起動）、`bash scripts/session_start_hook.sh` の相対パス解決が失敗し、**Session Start 手順の注入自体がsilent failする**リスクがある（`.claude/settings.json` のコマンド実行自体はClaude Code側のcwdに依存するため、本棚卸しでは実際の失敗事例は確認できていない＝再現条件は「repo root外からのセッション開始」という推測に留まる）。

### b-4. settings.json の絶対パスにユーザホームディレクトリがハードコードされている

`stop_hook_inbox.sh` と `post_tool_heartbeat.sh` の登録コマンドはいずれも `/Users/yamanaka/tools/multi-agent-shogun/...` という単一ユーザー環境に固有の絶対パスを直書きしている。別マシン・別ユーザーで本リポジトリを clone した場合、これらのhookは即座にコマンド解決に失敗する（b-3のリスクとは逆方向＝相対パスなら環境非依存だが絶対パスは環境依存になる、というトレードオフの帰結）。マルチエージェント基盤を他環境へ展開する前提がある場合は設計上の既知課題となる。

### b-5. PostToolUse hook に timeout 未指定

`.claude/settings.json:36-45` の PostToolUse hook only entry に `timeout` フィールドが無い（SessionStart=10s, Stop=60sは明示）。`touch` 1コマンドのみなので実害は極小だが、他2 hookとの記述一貫性が無い（コピペ漏れの可能性）。

### b-6. session_start_hook.sh のログ書き込み失敗が握りつぶされる

`:45-48` で `mkdir -p "$LOG_DIR" || true` および ログ追記コマンド自体にも `|| true` が付与されており、ログ書き込みが失敗しても hook の実行は継続する（`set -e` を使わない graceful degrade方針, `:26`コメントと整合）。意図的な設計だが、`logs/`ディレクトリの書き込み権限問題等が起きた場合、**hookの発火自体が記録されないため障害検知が遅れる**。

---

## (c) 改善判定

### 分類1: tsukaiban 要件化（新プログラムの設計に最初から組み込むべき）

| # | 要件 | 根拠 |
|---|---|---|
| 1 | idle/busy 状態は bash の flag ファイル（`/tmp/shogun_idle_*`）ではなく、単一プロセス内の型付き状態（enum等）として一次仕様化する。ファイルベースの「消えたら永久デッドロック」というクラスの障害（b-1）は状態を共有メモリ/プロセス内状態に統一すれば構造的に排除できる | b-1, a-2(idle-flag三者契約) |
| 2 | heartbeat/liveness 判定は「ツール呼び出し完了」単位ではなく、実行中ツールの開始時刻も含めた liveness モデルにする（実行中を示す状態を持てば、単一長時間呼び出し中の heartbeat 空白問題（b-2）はそもそも発生しない） | b-2 |
| 3 | hook（またはtsukaiban上の相当コンポーネント）の起動コマンドはリポジトリルート相対の環境非依存な解決方式にする。ユーザー固有絶対パスのハードコード（b-4）や cwd依存の相対パス失敗（b-3）はどちらもtsukaibanでは起こり得ない設計にする | b-3, b-4 |
| 4 | 三者間（本ユニット⑨相当・busy判定④相当・エスカレーション⑤相当）で共有するスキーマ（idle/busy状態・heartbeat鮮度）は、tsukaiban内で一度だけ型定義し、契約変更時にコンパイルエラーで検知できるようにする（現行bashでは契約はコメントでのみ記述され、暗黙の合意に依存） | a-2 三者契約全体 |
| 5 | Claude Code側の hook input スキーマ（`stop_hook_active`, `last_assistant_message` 等）への依存は、バージョン非互換時に検知可能な形（スキーマバリデーション+明示的エラー）にする。現行は `.get(..., default)` で静かにフォールバックし、非互換に気づけない | stop_hook_inbox.sh入力契約 |
| 6 | 障害検知のためのログ書き込みは best-effort ではなく、失敗時にメトリクス/アラートへ反映する経路を用意する（b-6の「ログ失敗が握りつぶされる」問題の恒久解） | b-6 |

### 分類2: 殿判断要（設計方針・優先度・スコープの意思決定が必要）

| # | 論点 | 選択肢 |
|---|---|---|
| 1 | b-3（session_start_hook.sh の相対パス, cwd依存リスク）は実害未確認の推測レベル。tsukaiban移行まで現状維持でよいか、bash側で `stop_hook_inbox.sh` と同様に絶対パス化する暫定パッチを別cmdで当てるべきか | 現状維持 / 暫定パッチ（絶対パス統一） |
| 2 | Codex CLI（ashigaru5/6相当）を将来再稼働させる計画があるか。ある場合、tsukaiban設計でCLI非依存のliveness機構（pane解析に頼らない）を最初から組み込む優先度が上がる（a-2 CLI別差分節） | 計画なし（現状のpane解析フォールバックのままでよい） / 計画あり（優先度を上げる） |
| 3 | b-4（ユーザー固有絶対パスのハードコード）はマルチマシン展開の予定があるかどうかで対処優先度が変わる。現状は単一マシン運用ゆえ許容範囲か、それとも早期に環境変数化すべきか | 許容 / 早期環境変数化 |

---

## (d) tsukaiban 要件示唆（まとめ）

- 本ユニット⑨（hook契約）は tsukaiban 上では「Claude Code の SessionStart/Stop/PostToolUse という**外部イベント**を受け取るアダプタ層」として存続する（Claude Code自体がhook機構を提供する限り、bashスクリプトをF#プロセス起動に置き換える形は残る）。ただし、hookが「何を書き込み・何を読み取るか」という**契約の中身**（idle/busy状態、heartbeat鮮度）は、①inbox_write.shの棚卸しで確立した「冪等・型安全な受け渡し」の要件（[[reference_inbox_write_triple_quote_corruption]]等）と同様の原則を適用し、bashのflagファイル方式から解放すべきである。
- idle-flag/heartbeatは「⑨（本ユニット, 書き手）↔④busy判定↔⑤エスカレーション」の**三者契約**であり、tsukaiban設計時にこの3ユニット相当のコンポーネントを同時に見て一次設計する必要がある（本ユニット単独では設計が閉じない）。
- CLI別差分（Claude hookのみ発火・Codexはpane解析フォールバック）は、現体制（全claude）では潜在化しているが、要件としては「liveness機構はCLI種別に依存しない設計にする」という形で残す必要がある（a-2 CLI別差分節）。
- Claude Code本体（SessionStart/Stop/PostToolUse hookのJSON入出力スキーマ）への依存は、tsukaiban側では**バージョン変更検知**を組み込む設計にする（分類1-5）。

---

*作成: ashigaru4 (subtask_491_unit09_hook) — 2026-07-03*
