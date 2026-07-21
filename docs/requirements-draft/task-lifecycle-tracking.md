# 要件: タスク lifecycle 追跡（assigned→started→done）を nudge/escalation の正典に

- 起草: 軍師（cmd_491 tsukaiban 要件化 / 殿裁定 2026-07-06）
- 対象ユニット: ③ send_wakeup（nudge）/ ⑤ escalation（状態機械）
- 正典 memory: `project_tsukaiban_req_task_lifecycle_tracking`
- 関連正典: `docs/design/notification-transport.md`（通達=tmux stdin 主経路・置換でなく堅牢化）・`docs/spec-legacy-inbox-watcher.md`
- 性質: **仕様改善（tsukaiban 要件）**。現行 bash は直さず、後継 tsukaiban 設計へ反映。

---

## 1. 停滞根因（実インシデント 2026-07-06）

現行 inbox_watcher の nudge/escalation は **inbox の read/unread のみ**を駆動条件とする。これが停滞を生む連鎖:

1. watcher は「未読メッセージが在る間」だけ nudge する（read:true になると nudge 停止）。
2. エージェントが inbox を読んで `read: true` にした後、**タスク未実行のまま idle 落ち**すると、再起の signal 源が消える（未読が無い＝nudge されない）。
3. 実犯: **ashigaru2 authz task_assigned が read:true×2 でも未実行**のまま停滞（メッセージは「見た」が、タスクは「着手していない」）。

**核心の欠陥**: `read: true`＝「メッセージ受領」であって「タスク着手/完了」ではない。read/unread を進捗の正典にしているため、「受領したが未着手」の穴を検知・回復できない。

---

## 2. 要件（芯 4 点）

### R-1: タスク lifecycle を実行状態で追跡（read/unread でなく）
- 状態モデル: **assigned → started → done**、加えて `blocked`/`waiting_approval`/`failed`（R-4 参照）。
- **実行状態を正典**とする。`read: true` は「受領」フラグに降格し、進捗判定には使わない。
- 状態の所在: `queue/tasks/{agent}.yaml` の `status` を正典化（現行 assigned/done に `started` を追加）。エージェントは**着手時に `status: started` を自ら記す**（起点の明示 signal）。
  - 補助: pane 活動ヒューリスティックは started の**補完**に留め、正典は YAML の明示状態（notification-transport.md の「状態観測+リトライの状態機械化」方針に整合）。

### R-2: started 確認まで再 nudge を継続（③ nudge）
- nudge の停止条件を「未読が無い」から「**当該タスクが started 到達**」へ変更。
- assigned だが started 未達なら、read:true でも**再 nudge を継続**（受領済でも着手していなければ起こし続ける）。
- keystroke-free 経路（Stop hook 再給餌 / inotifywait 窓）を補完に最大活用（notification-transport.md）。

### R-3: escalation ラダーを状態遷移条件に統合（⑤ escalation）
- 現行の時間ベース ladder（0–2min 標準 nudge / 2–4min 復旧 nudge / 4min+ /clear）を、**lifecycle 状態遷移条件**に統合する。
  - 起点 = 「assigned へ遷移した時刻」（受領時刻でなく**割当時刻**基準）。
  - assigned のまま started 未達で時間超過 → ladder 昇段。
  - 最終段: started 未達が閾値超過なら**時間で /clear 復帰**（session reset → CLAUDE.md/task YAML 再読 → 再着手）。
- 誤爆防止は不変: 作業中 pane（started 済で実行中）へ /clear を撃たない・rate limit・在席 defer（notification-transport.md (a)）。

### R-4: 「意図的待機」を「真の停滞」と区別（誤爆 /clear 防止・★実証ケースで必須と判明）
- lifecycle に **`waiting_approval`（殿裁定/承認待ちの意図的 idle）・`blocked`（依存/前提未達で正当に停止）** を第一級状態として持つ。
- これらは「進捗なし」だが**健全**＝停滞でない。escalation ladder（R-3）は `waiting_approval`/`blocked` の間は **/clear を撃たない**（context を破壊すると待機理由が消え悪循環に陥る＝下記実証ケース）。
- 遷移: エージェントは「承認待ちで意図的に待つ」時 `status: waiting_approval`（+ 待機理由/解除条件）を自ら記す。承認/依存解消で `started` へ。
- watcher は `waiting_approval`/`blocked` を「stall」と誤認せず、**軽い再確認（解除条件の充足チェック）**に留める。真の stall（`assigned`/`started` のまま無進捗＝R-2/R-3）とは別扱い。

### 実証ケース（cmd_495 authz stall・2026-07-06・足軽2号）
- 経緯: 04:40 足軽2号が authz 設計 gap を発見し**承認待ちで意図的に待機**（正しい状態）。だが (1)全 inbox が read:true 化済で後続 nudge に新規未読なし→watcher の stall 検知が「進捗なし」を「固着」と**誤認**し 05:07 強制 /clear。(2)/clear で「承認待ちで意図的 idle」の文脈が消失→復旧後 task YAML(assigned) と家老直近指示(待機継続) が相反→再整合に手間取り再び無反応と映り nudge×3→再 /clear の**悪循環**。
- ★重要: harness block で詰まったのではない＝Edit 未着手の待機が**正**だった。根本＝『承認待ちの意図的 idle』と『真の停滞』を区別できぬ**状態追跡の欠如**。
- 教訓: R-1（started 追跡）だけでは不足。R-4（waiting_approval/blocked を lifecycle の第一級状態にし、その間は /clear を撃たない）が無いと、正しく待機中のエージェントを破壊して悪循環を生む。read/unread ベースの stall 検知は特にこの誤爆を起こす（受領済＝未読ゼロ＝「起こす手段なし」なのに時間で /clear へ突入）。

---

## 3. 設計示唆（後継 tsukaiban 向け・非確定）

- **状態遷移の権威**: watcher は「inbox 未読集合」でなく「タスク status 集合」を監視。status 遷移（assigned→started→done）をイベント源に。
- **started の発火**: (案A) エージェントが着手時に `status: started` を書く（明示・確実・推奨）/(案B) pane 出力ヒューリスティック（補完・脆い）。案A を正典・案B を保険。
- **冪等・二重防止**: 同一タスクの started を複数回書いても害なし（[[reference_inbox_write_triple_quote_corruption]] 系の書込堅牢化と同様、状態書込も冪等に）。
- **可観測性**: 各タスクの (assigned_at, started_at, done_at) を記録し、stuck 検知（started_at 欠落 + assigned_at 超過）を明示。

---

## 4. 受入・検証観点（tsukaiban 実装時）

- 受領済（read:true）だが未着手（started 未達）のタスクが、時間で再 nudge → 最終 /clear で回復することを再現テストで固定。
- 作業中（started・実行中）pane へ /clear を撃たない（誤爆防止）ことを固定。
- 起点 = 割当時刻基準で ladder が進むこと（受領時刻基準でないこと）を固定。
- 本番相当の INOTIFY_TIMEOUT/rate-limit 実値で回す（高速 tick は競合を mask する既往の教訓）。

---

## 5. 非対象・制約

- **現行 bash は直さない**（殿裁定）。本書は後継 tsukaiban の要件蓄積。
- 通達トランスポートは tmux stdin 主経路を維持（headless 不採用・notification-transport.md）。
- 実装/テストは足軽・軍師は要件設計。tsukaiban repo の docs/ のみ・push は殿手番。
