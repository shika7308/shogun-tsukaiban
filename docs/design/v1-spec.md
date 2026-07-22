# shogun-tsukaiban v1 仕様（確定版）

- 確定: 2026-07-22 殿とのグリリングセッションにて全項目合意
- 正典参照:
  - [spec-legacy-inbox-watcher.md](../spec-legacy-inbox-watcher.md) — 移植対象の挙動棚卸し
  - [notification-transport.md](notification-transport.md) — headless 不採用・tmux stdin 主経路の裁定（2026-07-03）
  - [task-lifecycle-tracking.md](../requirements-draft/task-lifecycle-tracking.md) — v2 要件（本 v1 の非対象）

---

## 1. スコープ

### 1.1 v1 が置き換えるもの

| 旧コンポーネント | v1 での扱い |
|---|---|
| `scripts/inbox_watcher.sh`（読み・nudge・エスカレーション） | tsukaiban デーモンが置換 |
| `scripts/watcher_supervisor.sh`（watcher 再生成） | 単一プロセス化により役目消滅。常駐保証は tmux respawn（§4）へ |
| `scripts/inbox_write.sh`（書き込み層） | スプール投函の薄い bash ラッパに縮退（§3.2）。冪等マージはデーモンの責務に移管 |

### 1.2 v1 の非対象（v2 へ分離）

- **task lifecycle 追跡（R-1〜R-4）**: assigned→started→done の実行状態を nudge/escalation の正典にする要件。エージェント側契約の変更（instructions/hook 改修）を伴うため v1 から除外。v1 は「外部契約維持で bash と差し替え可能」を証明するリリースとする。
- 現行 bash 実装の修正（殿裁定により現行は直さない）。

### 1.3 移植の忠実度

**忠実移植（bug-for-bug 互換）を原則とする。** 旧実装の観測可能な挙動 — タイミング閾値・CLI 別差分・metsuke RC-1/RC-2 特例・stale-busy 拡張 — を等価に再現する。改善は実装品質（状態永続化・冪等・ステートマシン化・pane I/O 堅牢化）に限定し、挙動は変えない。

理由: 「bash 版と同じ入力に同じ出力」ならシャドー運転（§8）で機械的に等価性検証でき、動作差分 = バグと断定できる。挙動変更とプラットフォーム移行を同時にやらない。

**逸脱リスト運用**: 旧実装の明白なバグ（仕様意図に反する実装事故）は再現せず修正し、本 repo の逸脱リスト（`docs/design/v1-deviations.md`）に記録する。確定済みの逸脱:

1. メトリクス YAML（`queue/metrics/*_selfwatch.yaml`）の廃止 — 読者が存在しないことを確認済み（2026-07-22 調査）。必要になれば構造化ログ（§7）から集計する。

---

## 2. プロセスモデル

**単一プロセス**の F# デーモン（net10.0）が全エージェントを管理する。エージェント毎の監視は内部の async ループで並行実行する。

- 旧構成（supervisor + agent 毎 watcher プロセス）の既知の弱点 — 状態のプロセス分散・pgrep 文字列マッチの脆さ — を構成レベルで解消する。
- **ブローカー不死の不変条件**: agent 毎ループに例外境界を置き、1 agent の処理失敗が他 agent・デーモン本体に波及しない構造とする（旧実装の「全経路 return 0」の構造的置き換え）。
- エージェントの増減は registry/設定の再読込で追従する。

---

## 3. 書き込み層（maildir 型スプール）

### 3.1 方式

```
inbox_write.sh ──(一意名 tmp 書き → atomic rename)──▶ queue/spool/{agent}/{msg_id}.yaml
                                                          │
tsukaiban デーモン ──(回収・冪等マージ)──▶ queue/inbox/{agent}.yaml（唯一の書き手）
                                                          │ ファイル変更検知
                                                          ▼
                                                    nudge 判断（§5）
```

- 書き込み側はロック不要。一意ファイル名（msg_id）+ rename の原子性のみで競合が消える。flock は全廃。
- msg_id = スプールファイル名のため、同一メッセージの重複 append は構造的に不可能（2026-07-03 の同一 msg 222 回重複事故の設計レベル再発防止）。
- inbox YAML の書き手はデーモン 1 本に集約。エージェント側の Read/Edit（read:true 化）は外部契約として不変。

### 3.2 inbox_write.sh の縮退

呼び出し規約 `bash scripts/inbox_write.sh <target> <message> <type> <from>` は外部契約として維持する。中身は「msg_id 生成 → 単一メッセージ YAML を tmp に書く → mv」の数行の純 bash となる。tsukaiban バイナリの起動も Python も不要。

### 3.3 受容するトレードオフ

デーモン停止中は「永続化はされる（スプールに滞留）が inbox YAML に反映されない」窓が生じる。受容の根拠:

1. 現行も watcher 停止中は nudge が来ず、実質的な可視性は同等。
2. デーモン復帰時にスプール回収 → マージ → nudge で自己回復する（遅延はあるが喪失はない）。
3. 常駐保証（§4）により停止窓は秒単位。

---

## 4. 常駐と起動

- **専用 tmux セッション（`tsukaiban`）の pane で前面実行**する。`remain-on-exit` + `pane-died` hook で自動 respawn。閲覧は `tmux attach -t tsukaiban`。
  - 【運用修正 2026-07-22】当初は「shogun セッション内の専用 window」としたが、attach 時のアクティブ window を奪い殿と将軍の対話を妨げる実害が出たため、専用セッションへ分離。「tmux 上で前面実行・可視・自動 respawn」という決定の本質は不変。
- 根拠: この系の存立基盤は tmux であり、tmux より堅い常駐層に載せる意味が薄い。pane 前面実行は生死の確定検知（exit 表示）とログの直視を殿に提供し、可観測性重視の裁定（headless 不採用）と整合する。macOS/WSL2/docker で同一挙動。
- launchd/systemd への昇格は無人運転が必要になった段階（v2 以降）の検討事項。
- なお現行の watcher_supervisor.sh は実運用で起動されておらず（shutsujin が watcher を直接 nohup 起動）、事実上の常駐保証は現状存在しない。v1 の respawn hook は純増の改善である。

### 4.1 ビルド・配布

- setup 時（shutsujin_departure.sh）に `dotnet publish` で **self-contained 単一バイナリ**を生成し、pane はバイナリを直接実行する。実行ホストに .NET ランタイム不要。
- 鮮度チェック: ソース mtime > バイナリ mtime なら再 publish。respawn は既存バイナリの再実行のみで即時。

---

## 5. 督促層（nudge / エスカレーション）

旧仕様書 §「nudge 送出の抑制ゲート」「時間エスカレーション」「コンテキストリセット」「metsuke 逐次 QC」を忠実移植する。詳細規則は legacy spec を正とし、ここでは実装形態のみ定める:

- 抑制ゲート 7 段・エスカレーション ladder（Phase1/2/3）・metsuke RC-1/RC-2 を、**時刻・pane 状態・未読集合を引数に取る純関数のステートマシン**として実装する（副作用と判断の分離）。
- send-keys 送出は sleep 調整でなく「pane 状態の観測 + リトライ」の状態機械とする（notification-transport.md 裁定の実装化）。テキストと Enter の分離送信・capture による残存確認・リトライ上限は旧挙動と等価。
- keystroke-free 経路（Stop hook 再給餌・エージェント self-watch）は補完として最大活用し、send-keys は「完全 idle の agent を起こす最終手段」に最小化する現行方針を継承。

### 5.1 安全不変条件（型レベル強制）

以下はテストで守るだけでなく、**F# の型と構造でコンパイル時に強制**する:

1. shogun pane へ CLI コマンド注入禁止・Escape エスカレーション禁止（例: send 系関数は shogun からは構築不能な `SafeTarget` 型のみを受け取る）
2. busy 中のエージェントへ /clear を送らない
3. 配達失敗でブローカー本体を死なせない（§2 の例外境界）

### 5.2 CLI アダプタ

- 5 CLI（claude / codex / copilot / kimi / opencode）の差分規則（リセットコマンド・Phase2 可否・スロットル値・前置き等）を**全て移植**し、判断表として単体テストで全カバーする。
- ただし**動作検証済みと宣言するのは claude + 不明時の codex-safe フォールバックのみ**。copilot/kimi/opencode は「規則実装済み・実機未検証」と README に明記する（SKIP=FAIL の精神。検証していないものを検証済みと言わない）。

---

## 6. 状態管理

### 6.1 状態の2系統

| 系統 | 実体 | v1 での扱い |
|---|---|---|
| エージェント共有状態（**外部契約**） | `queue/inbox/{agent}.yaml`・`queue/tasks/{agent}.yaml`・idle/heartbeat フラグファイル | 一切変えない。エージェントの Read/Edit 慣行もそのまま |
| watcher 私有状態 | 旧: bash プロセス内変数（FIRST_UNREAD_SEEN・METSUKE_TRIGGER_ID・NEW_CONTEXT_SENT・スロットル時刻・LAST_CLEAR_TS 等） | `queue/state/tsukaiban.json` へ永続化（新設） |

### 6.2 私有状態ストア

- **単一 JSON ファイル** `queue/state/tsukaiban.json`（gitignore 対象）。System.Text.Json（依存ゼロ・厳格パーサ）。
- 書き込みは**状態遷移の都度** tmp + atomic rename。書き手はデーモン 1 本のためロック不要。
- **優先順位規則: inbox YAML が常に正、JSON は補助。** 起動時に両者を突き合わせ、矛盾したら YAML 側を信じて再構築する（例: JSON にエスカレーション進行中とあるが未読が消えていれば破棄）。
- 形式の使い分け原則: **人とエージェントが読む境界 = YAML、機械の私有 = JSON**。YAML は LLM の読解・Edit に有利（トークン効率・行指向）だが、プログラムが高頻度に書く私有状態には JSON の厳格さを採る。
- SQLite / JSONL イベントログは v1 では不採用（数十キーの状態に過剰。YAML からの再構築可能性があるため履歴忠実性も不要）。v2 の lifecycle 追跡で履歴が要る段階で昇格を再検討。

---

## 7. 設定・ログ

### 7.1 設定（3層優先）

```
環境変数 > config/tsukaiban.yaml > 組み込み既定値
```

- 環境変数名は旧名を維持（`ASW_*`・`ESCALATE_PHASE1/2`・`NUDGE_COOLDOWN_SEC*`・`INOTIFY_TIMEOUT`・`STALE_BUSY_LIMIT`・`HEARTBEAT_STALE`・`IDLE_FLAG_DIR` 等）。移行手順書と運用知識を無効化しない。
- 運用上の正典値は設定ファイルに明示。環境変数はテスト注入・一時上書き用。起動時に一度解決する。

### 7.2 ログ（二重出力）

| 出力先 | 形式 | 用途 |
|---|---|---|
| pane stdout | 人間可読の簡潔な行（時刻・agent・動作） | 殿が pane を見て生死と直近動作を把握 |
| `logs/tsukaiban.jsonl` | 構造化 JSONL（agent フィールド付き） | 障害調査（agent で grep・全 agent 時系列突き合わせ） |

- ローテーションはデーモン自前（10MB × 5 世代目安）。logrotate 等の外部依存なし。
- シャドー運転（§8）の判断ログも同 JSONL に `mode: shadow` で出力し、等価性検証の突き合わせ基盤を兼ねる。
- agent 毎ログファイル（`logs/inbox_watcher_{agent}.log`）は廃止（読者なし・単一ファイルの方が複数 agent 絡みの障害調査に強い）。

---

## 8. 移行戦略（3段階）

| 段階 | 内容 | 切り戻し単位 |
|---|---|---|
| 1. シャドー運転 | tsukaiban を全 agent 分起動するが**送信しない**。「本来なら今 nudge/clear を送る」判断のみログし、bash watcher の実動作と突き合わせて忠実移植を本番トラフィックで検証 | デーモン停止のみ |
| 2. 書き込み層切替 | `inbox_write.sh` の中身をスプール投函に差し替え（書き手スクリプトは 1 本のため全 agent 一括）。tsukaiban が YAML マージの唯一の書き手になる。bash watcher は YAML を読むだけなので督促を継続でき、マージの変更が従来通り inotify を叩く | スクリプト 1 本を戻す |
| 3. 督促層の agent 単位切替 | 低リスクの足軽 1 体から bash watcher を止め tsukaiban が送信を引き継ぐ。**metsuke（RC-1/RC-2 の最複雑ケース）は最後**。全 agent 移行後に bash watcher・supervisor を退役 | agent 1 体ずつ |

---

## 9. テスト戦略（4層）

| 層 | 内容 |
|---|---|
| 1. 純関数単体テスト | エスカレーション・ステートマシン、抑制ゲート 7 段、メッセージ分類、CLI 判断表（5 CLI 全部）を副作用ゼロの純関数として、時刻・pane 状態を引数注入でテスト |
| 2. 偽 tmux / 偽 FS 結合テスト | tmux・FS 監視をインターフェース抽象化し、フェイクで安全不変条件（§5.1）と RC-1/RC-2 シナリオを固定 |
| 3. 実 tmux E2E | 実 tmux + ダミー pane で send-keys 実挙動（Enter 分離・リトライ）の smoke に限定 |
| 4. シャドー運転 | §8 段階 1 が本番等価性テストを兼ねる |

- 閾値は**本番相当の実値**で回す（高速 tick は競合を mask する既往の教訓）。テスト注入は §7.1 の環境変数上書きで行う。

---

## 10. ライセンス

**MIT**（親リポジトリ multi-agent-shogun と同一）。

---

## 11. 受入基準（v1 完了の定義)

1. シャドー運転で bash watcher との判断差分がゼロ（逸脱リスト記載分を除く）
2. 安全不変条件 3 点が型レベル強制 + 結合テストの双方で固定されている
3. 段階移行 3 ステップが完了し、bash watcher / supervisor / 旧 inbox_write 本体が退役
4. デーモン再起動をまたいでエスカレーション文脈（METSUKE_TRIGGER_ID 相当等）が保持されることを再現テストで固定（旧障害 RC-1 の再発防止）
5. スプール投函の並行書き込みで重複・喪失ゼロを負荷テストで確認（222 回重複事故の再発防止）
