# ユニット⑪ inbox_watcher.sh watcher-core（daemon・lock・main loop・metrics）棚卸し

対象: `scripts/inbox_watcher.sh`（multi-agent-shogun repo, 1473行）のうち以下4範囲のみ。
- daemon 起動部: `:28-114`
- lock 関数: `:139-159`
- main loop: `:1401-1463`
- metrics: `:200-223`

★殿訂正により **read-only・文書化のみ**。m-a-s の bash コードは一切変更していない。
②(読取 `:415-509` = `get_unread_info()`)とはファイル分担のみ異なり同一ファイル。本ユニットは
その範囲を扱わない（重複防止）。テンプレは①`01_inbox_write.md`に準拠。

---

## (a) 現行挙動（実 file:line）

| 項目 | 実装箇所 | 挙動 |
|---|---|---|
| 起動引数 | `:32-34` | `$1`=AGENT_ID, `$2`=PANE_TARGET, `$3`=CLI_TYPE（省略時 `claude`、後方互換） |
| testing guard | `:28, 1401` | `__INBOX_WATCHER_TESTING__=1` のとき、引数パース(`:28-93`)と main loop(`:1401-1463`)を丸ごとスキップ。関数定義自体（lock/metrics 含む）は常にロードされる |
| 引数バリデーション | `:39-42` | AGENT_ID/PANE_TARGET のいずれかが空なら usage を stderr に出して exit 1 |
| inbox 初期化 | `:44-48` | `queue/inbox/{agent}.yaml` が無ければ `mkdir -p` + `messages: []` で新規作成 |
| 初期 idle flag | `:52-57` | **`CLI_TYPE == "claude"` のときのみ** 起動直後に `${IDLE_FLAG_DIR:-/tmp}/shogun_idle_${AGENT_ID}` を touch（`fix: e6e484a` 「CLI起動直後はwelcome画面=idleなのにstop_hook未発火でfalse-busy化するのを防ぐ」）。codex/copilot/kimi/opencode は起動時点でこの flag が作られない（他経路 `:1094,1220,1382` で後追いで作られる） |
| 外部ライブラリ読込 | `:59-70` | `lib/cli_adapter.sh`（Codex の `/new` 後 startup prompt 取得用）と `lib/agent_status.sh`（busy/idle 判定共通処理）を存在すれば `source` |
| OS 別 watch backend 選択 | `:72-92` | `uname -s` が `Darwin` → `fswatch`（未インストールなら ERROR exit 1、`gtimeout` 未インストールなら WARN のみで続行）。それ以外 → `inotifywait`（未インストールなら ERROR exit 1） |
| `timeout` 互換ラッパ | `:96-114` | macOS 標準に `timeout` コマンドが無い環境向け。`gtimeout` があれば alias、無ければ `sleep &`+`kill` によるピュア bash 実装にフォールバック |
| lock 取得 | `:139-155` (`acquire_inbox_lock`) | `mkdir "${LOCKFILE}.d"` をポーリング取得（0.1s×最大300回=**30秒**タイムアウト）。取得後、`flock` コマンドが存在すれば追加で `flock -x 200` を試行（失敗時は mkdir ロックを rmdir で解放して return 1）。**`flock -x 200` は fd 200 が呼び出し元で開かれている前提**（後述 a-2） |
| lock 解放 | `:157-159` (`release_inbox_lock`) | `rmdir "${LOCKFILE}.d"` のみ（flock の fd はサブシェル終了で自動解放される想定、明示 close なし） |
| metrics 更新 | `:200-223` (`update_metrics`) | 呼ばれるたびに `READ_COUNT`+1・`READ_BYTES_TOTAL`累積・`ESTIMATED_TOKENS_TOTAL`をbytes/4で概算加算。`FIRST_UNREAD_SEEN>0` なら `unread_latency_sec` を計算。`queue/metrics/${AGENT_ID}_selfwatch.yaml` に **毎回まるごと上書き**（追記ではない、`READ_COUNT`等は変数なので同一プロセス内累積値） |
| 起動時 pending 処理 | `:1404` (`process_unread_once`) | main loop に入る前に `process_unread "startup"` を一度実行（daemon 再起動時に溜まっていた未読を即処理） |
| main loop 監視方式 | `:1409-1445` | `INOTIFY_TIMEOUT`（既定30秒）で `inotifywait -t $T -e modify -e close_write "$INBOX"`（Linux）または `fswatch -1`+`gtimeout`／sleepポーリングフォールバック（macOS, backend種別は起動時に確定済み `WATCH_BACKEND`） |
| rc 別ディスパッチ | `:1448-1462` | rc=0（イベント発火）・rc=1（inotifywait watch invalidated＝Claude Code のatomic write でinode差し替え、イベント扱いで次ループへ）・rc=2（タイムアウト）の3値。rc=2 のときのみ `ASW_PROCESS_TIMEOUT` フラグで `process_unread "timeout"` 呼び出しを制御可能、それ以外は無条件で `process_unread "event"` |
| ループ内ディレイ | `:1454` | rc確定後に `sleep 0.3`（inbox 書き込み完了直後の読み取り競合を避けるデバウンス） |
| testing mode 例外 | `:1467-1473` | testing guard の**外**で `lib/agent_status.sh` を再 source（`agent_is_busy_check` がテストモードでも呼べるように。二重sourceは無害と明記） |

---

## (a-2) 呼び出し元・依存

- **daemon 起動元**: `shutsujin_departure.sh:965-1009`（`nohup bash scripts/inbox_watcher.sh <agent> <pane> <cli> >> logs/inbox_watcher_<agent>.log 2>&1 &` を shogun/karo/ashigaru1-6/metsuke/gunshi 分だけ起動）、`scripts/watcher_supervisor.sh:34-55`（`start_watcher_if_missing`：`pgrep -f "inbox_watcher.sh ${agent} ${pane}"` で単一起動を保証しつつ死活監視・再起動する常駐スーパーバイザ。pane 不一致時は stale 検知のみでログ WARN、強制killはしない）
- **停止元**: `scripts/stop.sh:25`（`pkill -f "scripts/inbox_watcher.sh"` で全員一括停止。個別停止の仕組みは無い）
- **lock 関数 (`acquire_inbox_lock`/`release_inbox_lock`) の呼び出し元**: `enqueue_recovery_task_assigned()`（`:327-334`, 呼び出しは本ユニット範囲外）と `get_unread_info()`（`:447-452`, ②の範囲）。両者とも `( ... ) 200>"$LOCKFILE" 2>/dev/null`（`:412`, `:508`）というサブシェル末尾リダイレクトで fd 200 を開いた**上で**この2関数を呼んでいる。つまり `acquire_inbox_lock` 単体は fd 200 を自分で開かない＝呼び出し元のシェル構文に依存する暗黙契約（詳細は b-2）
- **lock ファイル共有**: `LOCKFILE="${INBOX}.lock"` は `inbox_write.sh:15`（①棚卸し参照）と**同一パス**。watcher（読み手）と inbox_write.sh（書き手）が同じ `mkdir` ロックディレクトリ＋flock fd で協調する設計（cross-process coordination for OpenCode, `fix: c77c8a3`）
- **update_metrics の呼び出し元**: `process_unread()` 内 `:1106-1113`（`get_unread_info` 実行後、inbox ファイルサイズを `wc -c` して渡す。②の範囲）
- **RC-1 (cmd_490) との関係**: main loop の `INOTIFY_TIMEOUT`(既定30秒) の tick 境界が、`send_context_reset` のブロック時間(~16秒)と噛み合わず、busy→idle 遷移を観測し損なう競合を生んでいた（`fix: 2cfa2b0`）。main loop 自体のコードは今回の修正で変更されていない（変更は `process_unread` 内の状態管理ロジック側、②/他ユニット範囲）が、**「固定長ポーリング窓 vs. それより長くかかりうるブロッキング処理」という main loop 設計の構造的弱点**として要記録（詳細 b-3）

---

## (b) 問題点（再現条件）

### b-1. lock 待機タイムアウトの非対称（watcher 30秒 vs writer 5秒×3）

`acquire_inbox_lock`（`:143-147`）は `mkdir` 取得を **300回×0.1秒=30秒** まで待つ。一方 `inbox_write.sh`
の同名ロック（同一 `${INBOX}.lock.d`）は **50回×0.1秒=5秒** で1回のタイムアウトとし、それを3回リトライ
（試行間1秒sleep、①`01_inbox_write.md` (a) 参照）して失敗なら exit 1（＝メッセージ消失、①b-4）。

両者は同じロックディレクトリを奪い合う関係にあるため、ロック保持側（watcher の python 読取処理、または
writer の python 読書き処理）が **5秒を超えて**保持し続けると、writer 側は自分のタイムアウト設計により
先に諦めてリトライへ移行し、3回（累計 ~17秒程度）失敗すると完全にメッセージを失う。一方 watcher 側は
同じ状況でもなお30秒粘るため取得できる可能性が高く、**「メッセージを失っても良い」writer の方が先に
諦める設計**になっている。ディスク遅延やPython起動オーバーヘッドが一時的に伸びる環境（VPS/コンテナ等）
では、①既知の b-4（メッセージ完全消失）を誘発する条件の一つになり得る。

### b-2. `acquire_inbox_lock` の flock fd 200 は呼び出し元のシェル構文への暗黙依存

関数定義（`:139-155`）自体は `flock -x 200` するだけで、**fd 200 をどこで開くか関数内に一切記述が無い**。
実際には呼び出し元が `( ... ) 200>"$LOCKFILE" 2>/dev/null`（`:412`, `:508`）というサブシェルで包んで
初めて fd 200 が有効になる。関数名・関数コメント（`:329`, `:447` の「acquire_inbox_lock also takes flock
when available.」）だけを読んでも、この外部契約は分からない。今後 tsukaiban 側でこの関数を新しい呼び出し
元から使う場合（またはbash側に手を入れる場合）、fd 200 リダイレクトを伴わずに呼び出すと `flock -x 200`
が单に失敗し `acquire_inbox_lock` が `return 1` する（mkdir ロックは正しく解放される＝fail-closedなので
致命的破損はしないが、原因不明のロック取得失敗として観測される）。

### b-3. main loop の固定長ポーリング窓とブロッキング処理の競合（RC-1 と同型のクラス）

main loop（`:1411-1463`）自体は `INOTIFY_TIMEOUT`（既定30秒）の tick 単位でしか状態を再評価しない。
RC-1（`fix: 2cfa2b0`, cmd_490）は、この30秒 tick と `send_context_reset` のブロック時間(~16秒)が噛み
合わず、tick 境界をまたいだ busy→idle 遷移を観測し損ねてQC/clearが詰まった実例。今回の修正は
`process_unread` 側の状態管理（`METSUKE_TRIGGER_ID` 導入）で解決しており、main loop の tick 構造自体は
変わっていない。つまり **「main loop の30秒窓より長くかかる処理が新たに main loop 内・process_unread
内に追加されるたびに、同型の tick 競合が再発しうる」構造的リスクが残存**している（個別修正はモグラ叩き
になりがちで、根本的には tick 依存ではなくイベント/状態キー依存の設計が必要——実際 RC-1 修正はまさに
その方向に倒した局所修正）。

### b-4. daemon 起動部・main loop は自動テストで一切実行されない（テンプレ検証: git log + test 実在確認）

`tests/agent_selfwatch.bats` を含む全 bats テストは `export __INBOX_WATCHER_TESTING__=1` を設定して
`inbox_watcher.sh` を source しており、これは `:28` と `:1401` のガードにより **引数パース〜OS別
backend選択(`:28-93`)と main loop 本体(`:1401-1463`)を丸ごとスキップする**。該当箇所を参照する唯一の
テストは `TC-FR-002`（`grep -q` で `inotifywait -q -t ...` という文字列が存在するかを見るだけ）であり、
実際に fswatch/inotifywait の rc=0/1/2 分岐や gtimeout フォールバックが正しく動くかを検証していない。
`acquire_inbox_lock`/`release_inbox_lock`/`update_metrics` も同様に直接呼び出すテストが0件（`grep -rn
"acquire_inbox_lock\|release_inbox_lock\|update_metrics" tests/` が無ヒット）。①のテンプレ検証で得た
教訓（「file:line を読むだけでは気づけない、git log + .bats 確認が必須」）を本ユニットにも適用した結果、
**daemon/main loop/lock/metricsは「動いているように見えるが実行時挙動を保証する自動テストが存在しない」
コード**であると判明した。macOS実機（本セッション環境）での日常稼働実績はあるが、回帰検知力はゼロに近い。

### b-5. macOS fswatch フォールバック時、`gtimeout` 未インストールだとバックグラウンドプロセスが孤児化しうる

`:1417-1440`。`gtimeout` があれば `gtimeout "$INOTIFY_TIMEOUT" fswatch -1 ...` で完結するが、無い場合は
`fswatch -1 ... &` をバックグラウンド起動して `FSWATCH_PID` を保持し、ループ内で `sleep 2` ポーリングし
つつ生死確認 → タイムアウトなら `kill "$FSWATCH_PID"` する自前実装（`:1424-1439`）。この kill は **同じ
while ループの反復内でしか発生しない**ため、`inbox_watcher.sh` プロセス自体が `kill`/`pkill`（例:
`scripts/stop.sh:25` の一括停止、または watcher_supervisor.sh の再起動）で外部から先に終了させられた
場合、`FSWATCH_PID` の子プロセスは孤児化して残り得る（`pkill -f "scripts/inbox_watcher.sh"` は cmdline
に `inbox_watcher.sh` を含まない `fswatch` プロセスにはマッチしない）。README は `gtimeout`（coreutils）
導入を推奨しており通常はこの経路を通らないため実害は限定的だが、未導入環境や導入前の再起動連打時には
プロセスリークとして観測されうる。

### b-6.（軽微・要確認）初期 idle flag 作成が `CLI_TYPE == "claude"` のみ

`:54-57` は起動直後の idle flag touch を claude 限定で行っている（起動コメントは「CLI起動直後は
welcome画面=idleなのに false-busy 化するのを防ぐ」という一般的な理由付けだが、実装は claude 限定）。
codex/copilot/kimi/opencode は起動から最初のメッセージ処理・タイムアウト tick（最大30秒後）までの間、
idle flag が一切存在しない空白期間が生じる。これが意図的（他CLIは別の liveness 判定経路を持つ）か、
単に見落としで再発しうる潜在バグ（`fix: e6e484a` が対象にした false-busy デッドロックの部分的な作り込み
漏れ）かは、他CLI側の busy/idle 判定実装（`lib/agent_status.sh` 及び各CLI adapter）まで見ないと判断でき
ない。本ユニットの読取範囲外のため、殿判断要として分類2に計上する。

---

## (c) 改善判定

### 分類1: tsukaiban 要件化（新プログラムの設計に最初から組み込むべき）

| # | 要件 | 根拠 |
|---|---|---|
| 1 | ロック（mkdir+flock 二重防御の bash 実装）を、単一プロセス内の排他制御（F#の `lock`/`SemaphoreSlim`/actor等）に置き換え、**読み手・書き手で異なるタイムアウト値を独立に持たせない**（同一の待機ポリシーを一箇所で管理） | b-1 |
| 2 | 共有リソース（ロックのfd等）を取得する関数は、取得〜解放までを関数内で完結させる（呼び出し元のシェル構文・スコープに暗黙依存する設計を禁止する） | b-2 |
| 3 | ポーリング窓（tick）に依存した状態遷移検知をやめ、イベント駆動 or 明示的な完了シグナル（本来の非同期ジョブ完了通知）で状態を進める。固定長タイムアウト＋フラグ変数の組み合わせは、処理時間がタイムアウトを超えるたびに個別修正が必要になる（RC-1 のようなモグラ叩きを構造的に防ぐ） | b-3 |
| 4 | daemon起動・監視ループ・ロック・メトリクスの各層に、実行時挙動を検証する自動テスト（起動引数、OS分岐、rc分岐、ロック競合、メトリクス出力内容）を最初から用意する。「文字列がソースに存在するか」だけのテストは回帰検知力を持たないと明記し、テンプレ化しない | b-4 |
| 5 | 外部プロセス（フォールバック用ウォッチャ等）を起動する場合は、親プロセスの異常終了時にも確実に後始末されるよう、OS のプロセスグループ/trap EXIT等でライフサイクルを親に紐付ける | b-5 |
| 6 | 全 CLI 種別で一貫した liveness（busy/idle）初期化ロジックを持たせ、「特定CLIだけ特別扱い」の分岐を減らす（不要ならそもそも liveness 判定方式自体を単純化する） | b-6 |

### 分類2: 殿判断要（設計方針・優先度・スコープの意思決定が必要）

| # | 論点 | 選択肢 |
|---|---|---|
| 1 | b-1（lock タイムアウト非対称）は bash 実装の現行仕様として**現在も存在**する。tsukaiban 移行までの間、writer 側タイムアウトを watcher 側に合わせて延長する暫定パッチを別 cmd で当てるべきか、許容して移行を待つか | 現状維持 / 暫定パッチ |
| 2 | b-6（claude限定の初期idle flag）が意図的な設計か見落としかは、`lib/agent_status.sh` と各CLI adapter を読む②/他ユニット、または追加の棚卸しユニットでの裏取りが必要。裏取りを別途指示するか、tsukaiban側で liveness 判定方式ごと再設計するため深追いしないか | 追加棚卸し指示 / 深追いせず再設計に委ねる |
| 3 | b-5（fswatch孤児プロセスリスク）は `gtimeout` 導入前提で実害が小さい。README記載の推奨導入を必須化（インストールチェック追加）するか、tsukaiban移行で当該コードごと消えるため対応不要とするか | 必須化 / 対応不要 |

---

## (d) tsukaiban 要件示唆（まとめ）

- daemon起動・OS別バックエンド選択・タイムアウト互換ラッパといった「bashでの多重防御・環境差異吸収」
  コードは、tsukaiban が単一プロセス・単一ランタイム（.NET）で動く前提になれば、その大半（`timeout`
  ラッパ、fswatch/inotifywait 分岐、mkdirロック）が不要になる可能性が高い（①(d)と同じ構造の指摘）。
- ただし「排他制御の一元管理（b-1, b-2）」「ポーリング窓に依存しないイベント/状態設計（b-3, RC-1系統）」
  「daemon/main loopレベルの実行時テスト容易性（b-4）」「外部プロセスのライフサイクル管理（b-5）」の
  4点は、実装がbashからF#に変わっても**要件としてそのまま持ち越す**必要がある。
- 本ユニットで新たに確立した検証観点（「__INBOX_WATCHER_TESTING__ のようなテストガードが、実は検証対象
  コードを丸ごとスキップしていないか確認する」）は、①の「git log + .bats 確認」と並んで、②以降・棚卸し
  全般の標準チェック項目に加えるべきである。

---

## skill_candidate

found: false

理由: 本ユニットで見つかった問題（ロックタイムアウト非対称・fd暗黙契約・tick競合・テストガードによる
実質未テスト・孤児プロセスリスク）はいずれも本プロジェクト固有の bash 実装詳細に強く結びついており、
汎用スキルとして切り出せる再利用可能な手順ではないと判断した。強いて言えば「`__INBOX_WATCHER_TESTING__`
的なテストガードが対象コードを丸ごとスキップしていないか確認する」観点は棚卸しテンプレ側の工程改善
（(d)参照）に留め、スキル化は見送る。

---

*作成: ashigaru2 (subtask_491_unit11_watchercore) — 2026-07-03*
