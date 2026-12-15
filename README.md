# Wispr Slop

Free, local, Windows-native voice dictation in the style of Wispr Flow. Hold a hotkey, talk,
let go, and your words are typed into whatever app has focus: editors, browsers, the Claude
app, Windows Terminal, PowerShell, cmd.

Speech recognition runs entirely on your machine with OpenAI's Whisper `large-v3-turbo`
(via whisper.cpp, CUDA-accelerated). No account, no subscription, no audio leaves the PC.
The network is used once, to download the model.

> Independent project. Not affiliated with or endorsed by Wispr AI or Wispr Flow.

## Use

| Gesture | What it does |
|---|---|
| Hold **Ctrl + Win**, talk, release | Dictate (push-to-talk) |
| Double-tap **Ctrl + Win** | Hands-free: keep talking with keys released |
| **Ctrl + Win + Space** | Hands-free, without the double-tap |
| Press **Ctrl + Win** again | Finish hands-free dictation |
| **Esc** | Cancel the current dictation |
| Click the idle bar | Start hands-free dictation |

These match Wispr Flow's Windows defaults. Other Windows shortcuts that start with Ctrl + Win
(Ctrl + Win + Left/Right to switch desktops, Ctrl + Win + D) keep working: pressing any other
key during the hold cancels the dictation and lets the shortcut through.

Dictated text never contains a newline, so dictating into a terminal never runs a command on
its own. You press Enter.

### From the terminal

```powershell
wslop listen                    # talk, press Enter, the text prints
wslop listen | clip             # straight to the clipboard
git commit -m "$(wslop listen)"
wslop transcribe meeting.m4a -v # files too, with timing
```

## Install

Needs Windows 10/11 x64, the .NET 9 SDK, and for GPU speed an NVIDIA card with the
CUDA 13 runtime (falls back to CPU otherwise).

```powershell
.\install.ps1
```

This builds to `%LOCALAPPDATA%\Programs\WisprSlop`, adds a Start Menu entry, sets the app to
start with Windows (untick **Start with Windows** in the tray menu to stop that), puts `wslop` on
your PATH and starts the app. On first run it downloads the model
(`ggml-large-v3-turbo-q8_0.bin`, 834 MB) to `%LOCALAPPDATA%\WisprSlop\models`.

## Settings

Right-click the tray icon for insert mode (paste or type), language (English or auto-detect),
filler-word removal, the idle bar, and start-with-Windows. Everything else lives in
`%LOCALAPPDATA%\WisprSlop\settings.json`:

- `Vocabulary`: names and jargon to spell right (Wispr Flow's "dictionary"). Fed to Whisper as its prompt.
- `Model`: `large-v3-turbo-q8_0` (default), `large-v3-turbo-q5_0` (smaller), `large-v3-turbo` (full).
- `HotkeyCtrl` / `HotkeyWin` / `HotkeyAlt` / `HotkeyShift`: the modifier combo.
- `ClipboardRestoreDelayMs`: how long dictated text stays on the clipboard before your previous clipboard comes back (3 s, like Wispr Flow).

## How it works

| Piece | File | What it does |
|---|---|---|
| Hotkey | `Core/HotkeyHook.cs` | `WH_KEYBOARD_LL` hook on its own thread. Detects hold / double-tap / Esc. Injects an unassigned key (0xE8) while Win is held so the Start menu doesn't open. Never swallows modifier keys. |
| Microphone | `Core/AudioCapture.cs` | Default input device at 16 kHz mono, the format Whisper wants, so no resampling. |
| Recognition | `Core/Transcriber.cs` | Whisper.net over whisper.cpp. Model stays resident in VRAM. Beam search (5), no cross-dictation context, your vocabulary as the prompt. Trims silence and refuses near-silent clips, because Whisper invents "Thank you." on silence. |
| Clean-up | `Core/TextTidy.cs` | Drops um/uh, fixes spacing, capitalizes. Plain string rules, no model. |
| Insert | `Core/TextInjector.cs` | Same method Wispr Flow uses on Windows: clipboard + Ctrl+V, then restores your clipboard only if nothing new was copied. Kept out of Win+V history. Falls back to typing if the clipboard is locked. |
| Pill | `UI/PillWindow.xaml` | Always-on-top glass capsule that never takes focus (`WS_EX_NOACTIVATE`), so the caret stays in your app. |

## Known limits

- Windows blocks normal apps from sending keys into elevated (admin) windows. Run Wispr Slop as
  administrator to dictate into those.
- The glass look is drawn, not blurred: Windows' compositor only blurs rectangular windows, not a capsule.
- Some apps block pasting. Switch the tray's "Insert text by" to typing characters.

## Prompt translator skill

`skills/slop-translator` is a Claude Code skill that pairs with dictation: it repairs speech-to-text
mangling ("get hub" → GitHub), recovers what you meant, upgrades your wording to the precise
terms, and rewrites the request as a sharp prompt. Install by copying it to `~/.claude/skills/`.

To have every prompt translated as you send it, typed or dictated, copy `hooks/slop_translator_hook.py`
to `~/.claude/hooks/` and add this to `~/.claude/settings.json` (merge with what is there; set your
Python path and user name):

```json
"skillOverrides": { "slop-translator": "on" },
"hooks": { "UserPromptSubmit": [ { "hooks": [ { "type": "command",
  "command": "C:/Users/<you>/AppData/Local/Programs/Python/Python311/python.exe",
  "args": ["-I", "C:/Users/<you>/.claude/hooks/slop_translator_hook.py"], "timeout": 10 } ] } ] }
```

`"on"` translates every prompt of six or more words (slash commands and short prompts are left
alone); `"off"` turns the skill and the hook off. The change applies from the next prompt.

## Credits

Whisper (MIT, OpenAI) · whisper.cpp (MIT) · Whisper.net (MIT) · NAudio (MIT).
The skill builds on ideas from the MIT-licensed pstack skills by Lauren Tan.
