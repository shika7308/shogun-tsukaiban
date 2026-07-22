namespace Tsukaiban.Core

/// How a context reset is delivered for a given CLI.
type ResetCommand =
    | SlashClear
    | SlashNew
    /// copilot: C-c then relaunch `copilot --yolo`
    | RestartProcess

/// Per-CLI behavior differences, ported verbatim from the legacy spec's CLI table.
type CliRules =
    { Reset: ResetCommand
      SupportsModelSwitch: bool
      /// Phase2 Escape×2 + C-c escalation; others downgrade to a plain nudge.
      Phase2EscapeAllowed: bool
      /// codex: false — Phase3 context reset is non-destructive (nudge + timer reset).
      Phase3ResetAllowed: bool
      NudgeThrottleSeconds: int
      /// codex: leading "x" to dismiss the suggestion UI before the nudge.
      NudgePrefix: string option
      /// claude/codex need a startup prompt after reset (codex mandatory: /new has no auto-load).
      NeedsStartupPromptAfterReset: bool }

module CliRules =
    let forCli =
        function
        | Claude ->
            { Reset = SlashClear
              SupportsModelSwitch = true
              Phase2EscapeAllowed = false
              Phase3ResetAllowed = true
              NudgeThrottleSeconds = 60
              NudgePrefix = None
              NeedsStartupPromptAfterReset = true }
        | Codex ->
            { Reset = SlashNew
              SupportsModelSwitch = false
              Phase2EscapeAllowed = false
              Phase3ResetAllowed = false
              NudgeThrottleSeconds = 300
              NudgePrefix = Some "x"
              NeedsStartupPromptAfterReset = true }
        | Copilot ->
            { Reset = RestartProcess
              SupportsModelSwitch = false
              Phase2EscapeAllowed = true
              Phase3ResetAllowed = true
              NudgeThrottleSeconds = 60
              NudgePrefix = None
              NeedsStartupPromptAfterReset = false }
        | Kimi ->
            { Reset = SlashClear
              SupportsModelSwitch = true
              Phase2EscapeAllowed = true
              Phase3ResetAllowed = true
              NudgeThrottleSeconds = 60
              NudgePrefix = None
              NeedsStartupPromptAfterReset = false }
        | OpenCode ->
            { Reset = SlashNew
              SupportsModelSwitch = false
              Phase2EscapeAllowed = false
              Phase3ResetAllowed = true
              NudgeThrottleSeconds = 60
              NudgePrefix = None
              NeedsStartupPromptAfterReset = false }
