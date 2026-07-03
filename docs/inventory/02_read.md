# ユニット② 読取層（get_unread_info/fast・ロック）棚卸し

対象:
- `scripts/inbox_watcher.sh:415-509`（multi-agent-shogun repo）— `no_idle_full_read()` / `get_unread_count_fast()` / `get_unread_info()`
- `scripts/stop_hook_inbox.sh`（202行）— Claude Code Stop hook 内の unread カウント「第3経路」（`get_unread_info`/`get_unread_count_fast` とは別実装）

関連: `scripts/inbox_write.sh`（[[01_inbox_write.md]] 参照）, `tests/agent_selfwatch.bats`, `tests/unit/test_send_wakeup.bats`, `tests/unit/test_idle_flag.bats`, `tests/unit/test_stop_hook.bats`, `docs/spec-legacy-inbox-watcher.md`

棚卸し方針: ★殿訂正により **read-only・文書化のみ**。m-a-s の bash コードは一切変更していない。
テンプレは①(`01_inbox_write.md`)準拠 + (a-2)呼び出し元・依存関係を追加。
範囲注記: 軍師指定の line-range は `inbox_watcher.sh:415-509` + `stop_hook_inbox.sh` 全体。⑪(watcher-core)は同ファイルの別範囲（415未満/509超）を扱うため本書では扱わない。

---

## (a) 現行挙動（実 file:line）

### inbox_watcher.sh（415-509）

| 項目 | 実装箇所 | 挙動 |
|---|---|---|
| `no_idle_full_read()` | `:415-421` | timeout トリガー かつ `ASW_NO_IDLE_FULL_READ=1`（既定）かつ `FIRST_UNREAD_SEEN=0` の場合のみ true。true の間は fast-path のみで済ませ、ロック付きフル読み(`get_unread_info`)をスキップしてよいというゲート条件 |
| `get_unread_count_fast()` | `:424-439` | ロック**なし**。`.venv/bin/python3` で inbox YAML を読み、`unread_count = sum(not m.get('read', False))` を `{"count": N}` の JSON で返す。例外時は `{"count": 0}`（安全側フォールバック） |
| `get_unread_info()` | `:445-509` | `acquire_inbox_lock`（mkdir ロック＋`flock -x 200`、失敗時は `{"count":0,"specials":[]}` を返して即終了）→ `trap release_inbox_lock EXIT` でロック解放を保証 → ロック内で python3 が YAML を読み、①unread 抽出 ②`special_types=(clear_command, model_switch, cli_restart)` を特定 ③special があれば **その場で `read: true` に書き換えて `tmp+os.replace` で原子書き込み**（読み取りと副作用の書き込みが同一ロック内に同居） ④残りの normal メッセージから `has_work_trigger`（`task_assigned`、metsuke のみ `report_received` も含む）と `report_ids`（oldest-first の未読 `report_received` id 一覧、RC-1/cmd_490）を算出し JSON で返す |
| ロック方式 | `:139-158`（`acquire_inbox_lock`/`release_inbox_lock`、範囲外だが直接の依存） | `mkdir "${LOCKFILE}.d"` を 0.1s×300(=30s) ポーリング → 取得後 `flock -x 200`（`200>"$LOCKFILE"` で fd 割当。存在すれば追加ロック、コマンド不在でも mkdir ロックのみで進行） |
| 例外時のフォールバック | `:437-439`, `:507-508` | 両関数とも python 側 `except Exception` で `count:0` 系の安全値を返す。**呼び出し元は「例外で0件」と「本当に0件」を区別できない**（後述 b-2 に関連） |

### stop_hook_inbox.sh（第3経路 — Claude Code Stop hook 内の独自実装）

| 項目 | 実装箇所 | 挙動 |
|---|---|---|
| 起動契機 | `.claude/settings.json` `"Stop"` hook 登録（`bash scripts/stop_hook_inbox.sh`, timeout 60） | inbox_watcher.sh のデーモンループとは**完全に独立したプロセス**。Claude Code がエージェントの1ターン終了時に毎回起動する |
| unread カウント（ロック無し・grep） | `:71`, `:91`, `:134`, `:154` | `grep -c 'read: false' "$INBOX"` — YAML パーサを使わず**生テキストの行マッチ**でカウント。ロック取得なし |
| `stop_hook_active=true` 経路 | `:62-96` | 二度目以降の Stop hook 呼び出し（前回 block 済み）。idle flag を touch → grep で unread 再カウント → 0件でなければ即 `exit 0`（次サイクルで watcher の nudge に委ねる）。0件なら `inotifywait --timeout 55` で inbox 変更を待ち、タイムアウト後に再度 grep してから最終判定 |
| 通常経路の unread カウント | `:126-159` | 同じ grep パターンで初回カウント → 0件なら `inotifywait --timeout 55` 待機 → 待機後に再カウント → それでも0件なら `exit 0`、0件でなければ block 応答へフォールスルー |
| ブロック理由生成（第3の読取実装） | `:171-201` | `grep` とは別に、**独立した3つ目の python3 呼び出し**で `yaml.safe_load` により厳密パースし、未読先頭5件の `[from/type] content(80字)` サマリを組み立てる。`__STOP_HOOK_*` 環境変数経由で値を渡す（`content` を python ソース文字列に直接埋め込まない） |
| 過去の修正 | commit `d108517`（"fix(stop-hook): avoid shell quoting crash in inbox summary"） | 旧実装は①のb-2と同型の欠陥（`summary = '''$SUMMARY'''` のトリプルクォート埋め込み）を持っていたが、既に env var 経由に修正済み。現行コードはこの安全なパターンを採用済み |

---

## (a-2) 呼び出し元・依存関係

### inbox_watcher.sh 側

| 呼び出し元 | 箇所 | 用途 |
|---|---|---|
| `send_wakeup()` | `:929`（FIX-3） | nudge 送出**直前**に `get_unread_count_fast` で再カウントし、0件なら送出を中止（phantom nudge 防止の最終ガード） |
| `process_unread()` | `:1081`（fast-path） | サイクル開始時にまず `get_unread_count_fast` で件数だけ取得。`no_idle_full_read()` が true かつ `fast_count=0` ならロック付きフル読み(`get_unread_info`)を完全にスキップ（YAML全読みコスト削減、spec-legacy 弱点#3の緩和策） |
| `process_unread()` | `:1107` | fast-path をスキップできない場合（timeout以外のトリガー、または fast_count>0）に `get_unread_info` を呼び、special 処理・has_work_trigger・report_ids を取得 |
| `process_unread()` | `:1166` | `/clear`（`clear_command`）を実送信した直後、送信済みメッセージが `read:true` 化された最新状態を得るため `get_unread_info` を再呼び出し |

依存: 両関数とも `$SCRIPT_DIR/.venv/bin/python3` + PyYAML に依存（`.venv` 不在だと無言で例外→安全値フォールバックに落ちる。エラーが表面化しない）。`get_unread_info` はさらに `LOCKFILE`（グローバル、`${INBOX}.lock`）と `acquire_inbox_lock`/`release_inbox_lock` に依存。

### stop_hook_inbox.sh 側

| 呼び出し元 | 用途 |
|---|---|
| Claude Code ランタイム（`.claude/settings.json` Stop hook） | エージェントの**全ターン終了時**に無条件起動。inbox_watcher.sh のイベントループとは非同期・独立に同じ `queue/inbox/{agent}.yaml` を読む |
| 内部: `stop_hook_active` 分岐(`:62`) → grep(`:71`, `:91`) | 二重ブロックループ防止のための再確認 |
| 内部: 通常分岐(`:126`) → grep(`:134`, `:154`) | 初回判定＋`inotifywait`待機後の再判定 |
| 内部: ブロック応答生成(`:177`) | 上記 grep 判定が「unread > 0」を確定した後、初めて厳密 YAML パースでサマリ文字列を作る（grep 判定と YAML パースの二段構え） |

**同一ファイルに対する非同期読み手**: `queue/inbox/{agent}.yaml` は (1) `inbox_watcher.sh` の `get_unread_count_fast`（無ロック）、(2) 同 `get_unread_info`（mkdir+flock ロック）、(3) `stop_hook_inbox.sh` の grep×2＋python yaml×1（すべて無ロック）という**3系統・計5箇所の独立読み取り経路**が存在する。書き込み側は `inbox_write.sh` が `tmp+os.replace` で原子書き込みするため「壊れたファイルを読む」リスクは低いが、読み取り経路間でロックの有無・パース精度が不揃いである点は (b) で後述。

---

## (b) 問題点（再現条件）

### b-1. stop_hook の grep ベースカウントは YAML 非構造化テキストマッチ（誤検知の可能性）

`stop_hook_inbox.sh:71,91,134,154` は `grep -c 'read: false'` で YAML ファイルを**生テキストとして**走査する。`get_unread_info`（`inbox_watcher.sh:445-509`）が `yaml.safe_load` で構造化パースするのと対照的に、こちらは行パターンマッチのみで「本当に `messages[].read` フィールドか」を検証しない。
再現条件（理論上）: エージェント間の `content:` フィールドに、リテラルな `read: false` という文字列（例: 他エージェントの report YAML 断片を引用したメッセージ本文、バグ報告でこの inbox 実装のコード片を貼り付けた場合など）が含まれると、grep のカウントが実際の unread 件数より多くなる。逆に、YAML シリアライザの出力フォーマットが将来変わり `read: false` の空白・大文字小文字が変化すると（例: `read:false` や `read: False`）、grep 側だけが検出漏れを起こす。現状は `yaml.safe_dump` が一貫して `read: false`（小文字・半角スペース1つ）を出力するため実害は観測されていないが、**シリアライザの出力フォーマットという暗黙の契約に依存した脆い実装**である。

### b-2. `get_unread_count_fast()` に実装本体を直接検証する単体テストが無い

`tests/unit/test_send_wakeup.bats:175` および `tests/unit/test_idle_flag.bats` はいずれも `get_unread_count_fast() { echo "{\"count\": ...}"; }` で**関数自体をモック**しており、実際の python 実装（YAML 読み込み・カウントロジック・例外フォールバック）を直接叩くテストが存在しない（`tests/agent_selfwatch.bats` は `get_unread_info` を実体でテストしているが `get_unread_count_fast` は対象外）。
この関数は `process_unread()` の fast-path ゲート（`no_idle_full_read()`と組み合わせてフル読みをスキップするか決める）および `send_wakeup()` の送出直前ガード（FIX-3）という**2つの重要な安全弁**の入力になっており、ここが壊れる（例: JSON形式が崩れる、例外を握りつぶして常に0を返す）とフル読みが恒久的にスキップされ続けたり、nudge が常に抑制されたりする、というサイレントな機能停止に繋がり得るが、回帰テストではこの経路の実体は検証されない。

### b-3. `T-HOOK-001` は「stop_hook_active=true skips all processing」を実際には検証していない

`tests/unit/test_stop_hook.bats:57-61` のコメントは「全処理スキップ」を謳うが、実装(`stop_hook_inbox.sh:62-96`)は stop_hook_active=true でも idle flag の touch・grep によるunreadカウント・（unread=0の場合）`inotifywait --timeout 55` の待機を実際に行う。テストが即座に完了する（55秒待たない）のは、テスト環境で `queue/inbox/ashigaru1.yaml` が**存在しないため** `grep` が失敗して `UNREAD_COUNT=0` 扱いになり、かつ `inotifywait` が存在しないファイルの watch に失敗して即座にエラーで抜けるという副次的な理由による。本番相当（inbox ファイルが存在し unread=0）のケースでは実際に最大55秒ブロックする経路をこのテストは検証できておらず、テスト名と実挙動・テストのカバレッジに乖離がある。

### b-4. 同一ファイルへの複数回・非ロック読み取りによる読み取り間不整合（軽微）

`stop_hook_inbox.sh` の通常経路は「grep でカウント(:134)」→「（0件なら）`inotifywait`待機」→「grep で再カウント(:154)」→「（unread>0確定後）python yaml で内容サマリ生成(:177-201)」という**最大3回の独立した非ロック読み取り**を行う。この間に `inbox_write.sh` が新規メッセージを追記した場合、`UNREAD_COUNT`（grep由来の件数）と `summary`（yaml由来の内容）が異なるタイミングのスナップショットから生成され、ブロック理由メッセージの件数と実際に列挙される内容がズレる可能性がある。実害は「表示テキストの軽微な不整合」に留まり、メッセージ自体の消失や誤処理には至らない。

### b-5.（参考・良好事例）content 埋め込み脆弱性は stop_hook 側では既に是正済み

①の b-2（`inbox_write.sh:105` の `'''$CONTENT'''` トリプルクォート埋め込み、未修正）と同型の欠陥が `stop_hook_inbox.sh` にもかつて存在したが、commit `d108517`（2026-04-02）で `__STOP_HOOK_*` 環境変数経由の値受け渡しに修正済み。**同一クラスの欠陥に対する解決パターンが既にリポジトリ内に実例として存在する**ため、①の b-2 是正を検討する際はこの commit を参考実装にできる。

---

## (c) 改善判定

### 分類1: tsukaiban 要件化（新プログラムの設計に最初から組み込むべき）

| # | 要件 | 根拠 |
|---|---|---|
| 1 | unread 判定は**単一の型安全なクエリ関数**に統一する。現行は `get_unread_count_fast`（無ロック・python）／`get_unread_info`（ロック・python）／stop_hook grep（無ロック・テキストマッチ）の3系統が同じファイルに対して並存しており、仕様drift・不整合のリスクを持つ | b-1, b-4, (a-2)の3系統併存 |
| 2 | 「件数のみ」の軽量クエリと「詳細（特殊メッセージ処理込み）」のフルクエリは、**同一実装の異なる粒度のAPI**として提供し、bashスクリプトごとに再実装しない | b-1, (a-2) |
| 3 | 読み取りは常に一貫したスナップショットを返す設計にする（同一トランザクション/同一ロック内で件数と内容を取得し、b-4のような取得タイミングのズレを構造的に排除） | b-4 |
| 4 | fast-path 相当の軽量クエリにも実体を検証する単体テストを標準で要求する（モックのみで済ませない） | b-2 |
| 5 | 例外時のフォールバック値（"0件"）と「本当に0件」を呼び出し元が区別できるようにする（例: `Result<T,E>` 型やエラーlog の必須化） | (a) 例外時フォールバック |
| 6 | spec-legacy 弱点#3（YAML全読みコスト）・#7（エスカレーション状態機械のテスト困難性）は本ユニットの読取層と直結するため、tsukaiban ではインデックス/カウンタ管理または増分検知の設計を検討する | `docs/spec-legacy-inbox-watcher.md:134,138` |

### 分類2: 殿判断要（設計方針・優先度・スコープの意思決定が必要）

| # | 論点 | 選択肢 |
|---|---|---|
| 1 | stop_hook の grep ベース naive カウント（b-1）は実運用で誤検知が観測されていないが、tsukaiban 移行までの間このリスクを許容するか、それとも暫定で軽量な YAML パース（またはより頑健な行パターン）に置換する別 cmd を立てるか | 現状維持（許容） / 暫定パッチ |
| 2 | 3系統の unread カウント実装（`get_unread_count_fast` / `get_unread_info` / stop_hook grep）の重複は tsukaiban 完成まで統合しないか、それとも移行前に少なくとも stop_hook 側だけでも `get_unread_count_fast` 呼び出しに寄せる暫定統合を行うか | 現状維持 / 暫定統合 |

---

## (d) tsukaiban 要件示唆（まとめ）

- 読取層は tsukaiban では**単一プロセス内の関数呼び出し**（かつ単一の実装）に統合され得るため、bash側で3系統に分裂している「grep／無ロックpython／ロックpython」の重複実装は不要になる。ただし置き換え後も以下の性質は要件として持ち越す必要がある。
  - **件数のみの軽量クエリ**と**詳細フルクエリ**の2粒度API（`get_unread_count_fast`/`get_unread_info`の使い分けが担っていた「YAML全読みコスト削減」という設計意図そのものは有効）
  - special メッセージ（`clear_command`等）の**読み取りと既読化を同一トランザクション内**で行う一貫性（`get_unread_info`の現行挙動）
  - 例外時に「0件」を返す安全側フォールバックの継続。ただし本来のエラーとの区別も要件に加える
- stop_hook 相当の「エージェントターン終了時に毎回叩かれる」経路は、tsukaiban 側の同一クエリAPIを呼ぶ形に統一し、grep のような独自の軽量代替実装を持たせない（b-1/b-4 の再発防止）。
- fast-path 相当の軽量クエリには実体テストを標準工程化する（②で発見した b-2 のテンプレ拡張: ①の「git log + 既存テスト確認」に加え「モックだけで済んでいる関数が無いか」もチェック項目に追加すべき）。
- 本ユニットで①のテンプレに追加した (a-2)呼び出し元・依存関係 のステップは、複数の非同期プロセス（watcher デーモン vs Stop hook）が同一データソースを読む設計の把握に有効だったため、③以降でも標準ステップとして維持する。

---

## skill_candidate

found: false

---

*作成: ashigaru1 (subtask_491_unit02_read) — 2026-07-03*
