# shogun-tsukaiban（使番）

[multi-agent-shogun](https://github.com/yohey-w/multi-agent-shogun) のメッセージブローカー兼エージェント監督プログラム。bash 実装の `inbox_watcher.sh` / `watcher_supervisor.sh` を置き換える専用プログラムである。

**使番**とは戦国時代、武将間の伝令を届け、返答を督促し、戦場の様子を検分して報告した騎馬の役職。本プログラムは tmux pane 上で稼働する AI エージェントたちに対して、まさにその役目を果たす。

> English version: [README.md](README.md)

## ステータス

**実装済み・シャドー運転中（移行段階1）。** デーモンは全エージェントを shadow モード（判断ログのみ・送信なし）で監視し、bash watcher と並走している。v1 の確定仕様は [docs/design/v1-spec.md](docs/design/v1-spec.md)（2026-07-22 合意）、忠実移植からの逸脱は [docs/design/v1-deviations.md](docs/design/v1-deviations.md) を参照。旧実装の挙動詳細は棚卸し仕様書 [docs/spec-legacy-inbox-watcher.md](docs/spec-legacy-inbox-watcher.md) を正とする。

起動は `bash scripts/start-tsukaiban.sh`（publish + shogun セッションの専用 tmux window で前面実行・自動 respawn）。段階切替は `--live-agents ashigaru1,...` / `--all-live`。

## 何をするか

multi-agent-shogun は AI CLI エージェントの階層（将軍/家老/軍師/目付/足軽）を tmux pane で運用し、ファイルベースのメールボックスで通信する。shogun-tsukaiban はメールボックスと pane の間の「配達・監督」層を担う:

1. **伝令（配達）** — `queue/inbox/{agent}.yaml` の未読を監視し、`tmux send-keys` で最小限の起動シグナル `inboxN` を送って相手を起こす。メッセージ本文は tmux を通らない（エージェントが自分で inbox を読む）
2. **督促（エスカレーション）** — 未読が放置されたら時間経過で段階的に強度を上げる: 通常 nudge → 回復 nudge → 強制コンテキストリセット（`/clear`・`/new`）。CLI 種別（Claude Code / Codex / Copilot / Kimi / OpenCode）ごとの安全規則に従う
3. **監察（監督）** — watcher の生存監視、idle フラグ＋heartbeat ファイルによる busy/stale 判定、エージェント pane ごとに watcher を1本維持する

## 設計目標（bash 実装との比較）

| # | 目標 | 理由 |
|---|------|------|
| 1 | **外部契約を維持**する | inbox YAML スキーマ・`inboxN` nudge・special メッセージ3種（`clear_command`/`model_switch`/`cli_restart`）・idle/heartbeat フラグは、エージェント側 hook や instructions と共有されている |
| 2 | **状態の永続化** | bash 版はエスカレーションタイマや QC トリガ id をプロセス内変数で持ち、再起動で消える（実際に本番 QC 滞留の真因となった） |
| 3 | **書き込みの冪等化** | 書き込み層で msg id ベースの upsert。同一メッセージが222回重複 append される障害が実際に発生した |
| 4 | エスカレーションの明示的な**ステートマシン化** | bash 版は300行の手続き関数に埋没しておりテスト困難 |
| 5 | 堅牢な pane I/O | sleep 調整頼みの `tmux send-keys` 逐次送信を、観測・リトライ可能な配達に置き換える |

## 外部契約（壊してはならないもの）

- `queue/inbox/{agent}.yaml` — `messages: [{content, from, id, read, timestamp, type}]`
- 起動シグナル: pane へタイプされる文字列 `inbox{N}`（N=未読数）
- ブローカー自身が実行する special type: `clear_command`・`model_switch`・`cli_restart`
- busy/idle 判定ファイル: `${IDLE_FLAG_DIR:-/tmp}/shogun_idle_{agent}`・`shogun_heartbeat_{agent}`
- 安全不変条件: shogun pane へ CLI コマンドを注入しない／busy 中のエージェントに `/clear` しない／配達失敗でブローカー本体を死なせない

目付の逐次 QC リセットプロトコル（RC-1/RC-2）や CLI 別の癖を含む全挙動は [旧実装仕様書](docs/spec-legacy-inbox-watcher.md) を参照。

## リポジトリ構成

```
shogun-tsukaiban.sln
shogun-tsukaiban/          # F# コンソールアプリ (net10.0)
  Program.fs
docs/
  spec-legacy-inbox-watcher.md   # bash 実装の棚卸し（設計インプット）
```

本リポジトリは multi-agent-shogun リポジトリから `tools/shogun-tsukaiban` として git submodule 参照される。実行時は親チェックアウトの `queue/`・`logs/`・tmux セッションを操作する。

## ビルドと実行

.NET 10 SDK が必要。

```bash
dotnet build shogun-tsukaiban.sln
dotnet run --project shogun-tsukaiban
```

## ライセンス

[MIT](LICENSE)（親リポジトリ multi-agent-shogun と同一）。
