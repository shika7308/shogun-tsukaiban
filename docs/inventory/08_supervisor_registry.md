# ユニット⑧ watcher_supervisor + agent_registry + stop.sh 棚卸し

対象:
- `scripts/watcher_supervisor.sh`（multi-agent-shogun repo, 91行）
- `lib/agent_registry.sh`（127行）
- `scripts/stop.sh`（41行）

関連: `tests/unit/test_watcher_supervisor.bats`, `tests/unit/test_agent_registry.bats`,
`context/cmd_450_runbook.md`, `context/cmd_459_diag.md`（既知課題の一次資料）

棚卸し方針: ★殿訂正により **read-only・文書化のみ**。m-a-s の bash コードは一切変更していない。
テンプレは①（`01_inbox_write.md`）準拠 + (a-2)呼び出し元・依存 を追加。

---

## (a) 現行挙動（実 file:line）

### watcher_supervisor.sh

| 項目 | 実装箇所 | 挙動 |
|---|---|---|
| 起動時セットアップ | `:7-12` | repo root へ `cd`、`lib/agent_registry.sh` を source、`logs/` `queue/inbox/` を `mkdir -p` |
| pane base 解決 | `get_multiagent_pane_base` `:14-20` | `SHOGUN_PANE_BASE` 環境変数優先、無ければ `tmux show-options -gv pane-base-index`（既定 0） |
| inbox 初期化 | `ensure_inbox_file` `:22-27` | `queue/inbox/{agent}.yaml` が無ければ `messages: []` で新規作成 |
| pane 存在確認 | `pane_exists` `:29-32` | `tmux list-panes -a` の出力に `session:window.pane` が完全一致するか確認 |
| watcher 起動判定 | `start_watcher_if_missing` `:34-56` | ①pane が存在しなければ何もせず return 0(:41-43) ②`agent`+`pane` 完全一致の pgrep ヒットで既稼働と判定し return 0(:45-47) ③`agent` のみ一致（別 pane で稼働中＝stale）なら WARN ログを出し **return 0**（`:49-52`、新規起動しない＝FIX-1） ④どちらも無ければ `@agent_cli` pane option（既定 codex）を取得し `nohup bash scripts/inbox_watcher.sh <agent> <pane> <cli>` をログへリダイレクトして起動(:54-55) |
| watcher 一覧生成 | `watcher_specs` `:58-71` | `agent_registry_agents` で得た agent 毎に `agent_registry_pane_for_agent` で pane を解決し `agent\tpane\tlogfile` を出力 |
| 全 watcher 起動 | `start_all_watchers` `:73-78` | `watcher_specs` の各行に対し `start_watcher_if_missing` を実行 |
| メインループ | `:80-90` | テストガード(`__SUPERVISOR_TESTING__`)が立っていなければ、`--print-watchers` で dry-run 一覧のみ出力する分岐、それ以外は `start_all_watchers; sleep 5` を無限ループ |

### lib/agent_registry.sh

| 項目 | 実装箇所 | 挙動 |
|---|---|---|
| 設定ファイル解決 | `:8-9` | `AGENT_REGISTRY_SETTINGS`／`SHOGUN_SETTINGS_FILE` 環境変数で上書き可能、既定 `config/settings.yaml` |
| 既定 agent 一覧 | `agent_registry_default_agents` `:11-23` | ハードコード: `shogun karo ashigaru1..6 metsuke gunshi`（フォールバック用） |
| settings.yaml 解析 | `agent_registry_read_agents_from_settings` `:25-60` | awk で `cli:`→`  agents:` ブロックのキー（agent 名）をファイル記載順に抽出 |
| 一覧生成 | `agent_registry_agents` `:72-89` | 解析結果が空、または `karo` を含まない場合は既定一覧へフォールバック(:80-83)。`karo` を含む場合は `shogun` が無ければ先頭に補完し、**settings.yaml 記載順そのまま**を返す |
| multiagent 一覧 | `agent_registry_multiagent_agents` `:91-97` | 上記一覧から `shogun` を除いたもの |
| pane 番号算出（★核心） | `agent_registry_multiagent_pane_for_agent` `:99-114` | `agent_registry_multiagent_agents` を先頭から走査し、**一致した位置(idx)** に `pane_base` を足した値を `multiagent:agents.<N>` として返す。**実際の tmux pane 配置は一切問い合わせない**（settings.yaml 記載順＝pane 番号という前提に立つ、純粋な位置計算） |
| pane 解決の入口 | `agent_registry_pane_for_agent` `:116-126` | `shogun` は `shogun:main.0` に固定、それ以外は上記 multiagent 版に委譲 |

### stop.sh

| 項目 | 実装箇所 | 挙動 |
|---|---|---|
| シェバン／エラー処理 | `:1-3` | `set -euo pipefail` **なし**。コメントで用途（全バックグラウンドプロセス停止）と `Usage: bash scripts/stop.sh` を明記 |
| セッション強制終了 | `:7-8` | `tmux kill-session -t shogun` / `-t multiagent` を無条件実行。存在しなければ tmux が stderr にエラーを出すのみで、`set -e` が無いためスクリプトは継続する |
| プロセス停止ヘルパ | `stop_procs` `:12-22` | `pkill -f <pattern>` を実行し、成功なら「停止」、失敗（該当プロセス無し）なら「（未稼働）」を表示してカウント |
| 停止対象一覧 | `:24-28` | `watcher_supervisor.sh` / `inbox_watcher.sh`（**全 agent 一括**、agent 指定不可） / `ntfy_listener.sh` / `fswatch`（multi-agent-shogun 監視分） / `gtimeout`（fswatch ラップ分） |
| idle フラグ削除 | `:30-37` | `/tmp/shogun_idle_*` を `rm -f` し、削除確認のため再度 `ls` でグロブ判定 |
| サマリ | `:39-40` | 停止したプロセスグループ数を表示 |

### (a-2) 呼び出し元・依存

**watcher_supervisor.sh**
- 依存: `lib/agent_registry.sh`（source, `:10`）／`scripts/inbox_watcher.sh`（`nohup` で子プロセス起動, `:55`）
- 呼び出し元: **リポジトリ内に本スクリプトを起動する launcher が存在しない**（`start*.sh`／Makefile／session bootstrap を探索したが該当なし）。唯一の参照は `scripts/stop.sh:24`（`pkill` の停止対象パターンとしての参照であり起動元ではない）と `tests/unit/test_watcher_supervisor.bats`。運用上は `context/cmd_450_runbook.md:51`「watcher は必ず supervisor 経由（`bash scripts/watcher_supervisor.sh`）で起動すること」との記述どおり、**人間（殿）が手動で起動している**ことが前提。

**lib/agent_registry.sh**
- source元: `scripts/watcher_supervisor.sh:10`／`scripts/switch_cli.sh:45`／`scripts/agent_status.sh:150-151`（3箇所）
- 依存: `config/settings.yaml` の `cli.agents` ブロック（環境変数 `AGENT_REGISTRY_SETTINGS`／`SHOGUN_SETTINGS_FILE` で差し替え可）
- **利用のされ方が呼び出し元ごとに異なる（重要）**:
  - `agent_status.sh` は `agent_registry_multiagent_agents`（一覧取得のみ、`:163-166`）を使うだけで pane 計算には触れない → ordinal バグの影響を受けない。
  - `switch_cli.sh` は pane 解決を2段構えにしている（`:75-97`）。**Phase 1**（`:75-86`）で実際に `tmux list-panes` を全走査し `tmux display-message ... -p '#{@agent_id}'` で実 pane の `@agent_id` と照合、一致すればそれを採用（＝実配置ベース、正しい）。**Phase 2**（`:88-94`、Phase 1 失敗時のみ）で初めて `agent_registry_multiagent_pane_for_agent`（位置計算＝バグを含む）にフォールバックする。
  - `watcher_supervisor.sh` の `watcher_specs`（`:58-71`）は **Phase 1 相当の実配置照合を一切行わず**、`agent_registry_pane_for_agent`（位置計算）の結果をそのまま watcher 起動先に使う。→ 下記 b-1/b-2 の実害箇所はここ。

**stop.sh**
- 依存: なし（source なし、`pkill` パターンマッチのみ）
- 呼び出し元: リポジトリ内に無し。ヘッダコメント `:2-3` のとおり **殿が `bash scripts/stop.sh` を直接手動実行**する運用（D006＝エージェントは kill/pkill 禁止のため、本スクリプト自体もエージェントは実行不可）。

---

## (b) 問題点（再現条件）

### ★b-1. agent_registry の pane 位置計算が実 tmux 配置とズレる（実証済・未修正）

`agent_registry_multiagent_pane_for_agent`（`lib/agent_registry.sh:99-114`）は `settings.yaml` の
`cli.agents` **記載順（位置）**から pane 番号を機械的に算出するのみで、**実際の tmux pane 作成順・
`@agent_id` 配置を一切問い合わせない**。

**実例（`context/cmd_459_diag.md`, 軍師診断 2026-06-29）**: 2026-06-29 04:05 の watcher 再起動で、
settings 順（gunshi=idx1, metsuke=idx8）で pane を解決した結果、`metsuke` watcher が `agents.8`
（実際は gunshi の pane）へ、`gunshi` watcher が `agents.1`（実際は ashigaru1 の pane）へそれぞれ
誤バインドされた。04:05〜04:18 の13分間、metsuke 宛の nudge が gunshi の pane へ連続誤送信された
（`logs/inbox_watcher_metsuke.log` に実ログあり）。足軽5号→目付の `inbox_write` 自体は成功していた
（メッセージは正しく `queue/inbox/metsuke.yaml` に着地）が、**nudge（起こし）のみ誤配送**されたため
「メッセージが届いていない」ように見える phantom 様の症状を呈した（memory
`incident_inbox_watcher_phantom_nudge` の一部はこの機序と確定）。

**修正状況の確認**: `git log --oneline -- lib/agent_registry.sh` は2コミットのみで、直近は
`afdbd82`（2026-06-13、agent 名の置換のみ・pane 計算ロジック自体は無変更）。診断日 2026-06-29 以降、
本ファイルへのコミットは**存在しない**＝現在も未修正。`cmd_459_diag.md` 末尾でも「本 cmd では
実施せず・修正は cmd_450 本体＝殿/infra 手番」と明記されており、対応は保留中。

**テンプレ有効性への示唆**: `tests/unit/test_agent_registry.bats` の
`"pane mapping follows configured order and pane base"`（`:69-90`）は、この**位置計算方式そのものを
期待値としてテストしている**（実 tmux 状態を一切モックしていない＝仕様固定テストであり、
実配置とのズレを検知する回帰テストにはなっていない）。①で確立した「git log + 既存テスト確認」を
本ユニットでも実践した結果、「テストが緑＝正しい」ではなく「テストは現行(バグを含む)仕様を
そのまま固定しているだけ」という乖離を検出できた。

### b-2. watcher_supervisor.sh は switch_cli.sh 相当の自己防御（@agent_id 事前検証）を持たない

`switch_cli.sh` は pane 解決時に実 tmux `@agent_id` 走査（Phase 1、`:75-86`）を優先し、
`agent_registry` の位置計算（Phase 2）は失敗時のフォールバックに留めている（(a-2)参照）。
一方 `watcher_supervisor.sh` の `watcher_specs`（`:58-71`）は Phase 1 相当の検証を持たず、
`agent_registry_pane_for_agent` の結果を無条件に信頼して `inbox_watcher.sh` を起動する。
b-1 の実害（2026-06-29 誤バインド）が発生した経路はまさにこちらであり、`cmd_459_diag.md` の
修正方針②「送信前ガード（`@agent_id` 一致検証）」・③「launch source 一本化」は
未実装のまま（`git log` 上、`beb5fbc` 以降 `watcher_supervisor.sh` への変更はテスト追加
[`64c540e`] のみで、pane 解決ロジック自体は無変更）。

### b-3. supervisor 二重起動によるダブル watcher（FIX-1・修正済み）

`start_watcher_if_missing`（旧実装）は、agent 名のみ一致する stale watcher を検知した際に
WARN ログを出すだけで `return` せず、そのまま新規 `nohup` 起動に処理が続いてしまい、
同一 agent に対し watcher が二重に立ち上がり得た。`beb5fbc`（2026-06-28,
"fix(watcher): supervisor dedup per-agent to prevent double watcher (phantom nudge)"）で
WARN 直後に `return 0`（`:50-51` 相当、現行 `:50`）を追加し解消。kill 操作は行わず
（D006 準拠）新規起動を抑止するだけの設計。`tests/unit/test_watcher_supervisor.bats`
T-SUPER-001 で回帰カバー済み。

### b-4. supervisor プロセス自体の多重起動防止が無い

`watcher_supervisor.sh` は個々の agent watcher の重複起動は防ぐ（b-3 で修正済み）が、
**supervisor 自身**（`while true; do start_all_watchers; sleep 5; done` のメインループ、`:86-89`）
が複数プロセスとして誤って起動された場合を防ぐ pidfile/flock 等の仕組みが無い。
(a-2)のとおり、本スクリプトの起動元は repo 内に存在せず殿の手動起動に依存しているため、
誤って二重に手動起動された場合、2つの supervisor が同時に `pgrep`（`:45,49`）→`nohup`（`:55`）を
実行することになり、チェックと起動の間（TOCTOU）で理論上レースし得る（実運用での顕在化は未確認）。

### b-5. stop.sh はエラー処理無し・粒度が全停止のみ

`set -euo pipefail` が無く（`:1-3`）、`tmux kill-session`（`:7-8`）はセッション不在時に
tmux 自身のエラーを stderr に出すのみでスクリプトの成功/失敗表示（`stop_procs` の「停止」／
「（未稼働）」表示）には反映されない。また `inbox_watcher (全員)`（`:25`）は
`scripts/inbox_watcher.sh` という文字列一致で **全 agent の watcher を一括停止**するのみで、
特定 agent 1体だけを止めるオプションが無い。

---

## (c) 改善判定

### 分類1: tsukaiban 要件化（新プログラムの設計に最初から組み込むべき）

| # | 要件 | 根拠 |
|---|---|---|
| 1 | agent↔pane（あるいは agent↔ハンドル/チャネル）対応は、位置計算ではなく**実行時の実体そのもの**から単一の真実源として得る設計にする（tsukaiban が単一プロセスなら pane 文字列という概念自体が不要になり得る） | b-1, b-2 |
| 2 | 管理プロセス（supervisor 相当）自体の多重起動防止をコアAPIの一次仕様にする（pidfile/flock 等） | b-4 |
| 3 | 停止（shutdown）は全停止だけでなく agent 単位の粒度停止を一次サポートする | b-5 |
| 4 | プロセス／チャネルの起動元（何がいつどこから起動したか）を追跡可能にする設計にする（起動経路の一本化） | b-2, cmd_459_diag.md 修正方針③ |
| 5 | 「一度発生し修正済みの実障害」だけでなく「未修正のまま残っている既知バグ」も棚卸しで拾えるよう、git log 確認に加えて関連 incident doc（`context/cmd_*_diag.md` 等）の横断確認をテンプレの標準工程にする | b-1 テンプレ検証 |

### 分類2: 殿判断要（設計方針・優先度・スコープの意思決定が必要）

| # | 論点 | 選択肢 |
|---|---|---|
| 1 | b-1（pane 誤配）は cmd_459 で「本 cmd では実施せず・修正は cmd_450 本体＝殿/infra 手番」と診断済みのまま2026-06-29から未着手。tsukaiban 完成まで（＝bash 実装の運用継続期間）この既知バグを許容するか、`switch_cli.sh` 同様の `@agent_id` 事前検証を `watcher_supervisor.sh` にも追加する暫定パッチを別 cmd で当てるか | 現状維持（tsukaiban 移行待ち） / 暫定パッチ |
| 2 | `tests/unit/test_agent_registry.bats` の pane マッピングテストは現行（バグを含む）仕様をそのまま固定している。tsukaiban が異なる解決方式を採用した場合、この bash 実装＋テスト一式をどう扱うか（参考資料として残す／移行完了後に削除） | 保持 / 削除 |
| 3 | b-4（supervisor 自体の多重起動防止なし）は実運用で顕在化した記録が無い（殿が手動で単一起動を徹底している前提と推測）。tsukaiban 前提でこのまま許容するか、bash 側にも簡易ロックを別 cmd で足すか | 許容 / 簡易ロック追加 |

---

## (d) tsukaiban 要件示唆（まとめ）

- 現行の「supervisor が5秒ポーリングで `pgrep` により生死確認→無ければ子プロセスとして起動」という
  モデルは、tsukaiban が単一の長期プロセスになるなら本質的に別物になる（外部プロセスの生死監視では
  なく、単一プロセス内の agent 別ハンドラ／アクターの起動・監視になるはず）。ただし
  「多重起動防止」「起動失敗時の扱い」という**要件自体**は実装が変わっても持ち越す必要がある。
- pane/agent 対応表を「設定ファイルの記載順から算出する値」として扱う設計（現行 `agent_registry.sh`
  の根本前提）は tsukaiban では踏襲すべきでない。実行時の実体（プロセス・チャネル・接続）を
  唯一の真実源とし、位置計算に頼らない設計が b-1/b-2 の根治になる。
- stop（graceful shutdown）は OS プロセスへの `pkill` ではなく、管理プロセスへの明示的な
  シャットダウンコマンド（IPC/シグナル/API）にすべきで、agent 単位の粒度は最初から
  CLI/API でサポートする。
- 本ユニットは①の教訓（"git log + 既存テスト確認をテンプレの標準工程にする"）に加えて
  「関連 incident doc（`context/cmd_450_runbook.md`, `context/cmd_459_diag.md`）の横断参照」を
  実践した。コード＋インシデント文書＋テストの3点セット参照により、**未修正のまま残っている
  既知バグ**（b-1, b-2）を「テストは緑だが実は不十分」という形で拾えた。この3点セット参照は
  ②以降のテンプレ拡張としても有効と判断する。

---

## skill_candidate

```yaml
skill_candidate:
  found: false
```

本ユニットは file:line 単位の棚卸し＋既存 incident doc（cmd_450/459）の横断参照という
一回性の調査作業であり、繰り返しパターンとして独立スキル化すべき要素は特に見当たらなかった。
（①QC で `skill_candidate` 欄の記載漏れが FAIL 理由となった教訓を踏まえ、`found:false` を
本文書・report 双方に明記する）

---

*作成: ashigaru3 (subtask_491_unit08_supervisor) — 2026-07-03*
