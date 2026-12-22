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
| Hold **Ctrl + Space**, talk, release | Dictate (push-to-talk) |
| Double-tap **Ctrl + Space** | Hands-free: keep talking with keys released |
| Press **Ctrl + Space** again | Finish hands-free dictation |
| Hold **Ctrl + Win**, talk, release | Dictate a prompt and type the Slop translator's developer-ready version of it (double-tap for hands-free, as above) |
| Hold **Ctrl + Shift + Space**, say a command, release | Voice control: Wispr Slop does it on your PC (see below) |
| Select text, tap **Ctrl + Alt** | Rewrite the selection as a clear prompt, under the glass |
| Hold **Ctrl + Alt**, say what you want, release | Write for me: the local model writes it (a reply, a message, an email) and types it into your box. It uses the text on screen, like a name in a chat thread (read on your PC, nothing is sent anywhere; set `"ReadWindow": "ask"` or `"never"` in settings.json to change that), and it never presses Send. Ctrl+Z takes it back |
| **Esc** | Cancel the current dictation |
| Click the idle bar | Start hands-free dictation |
| Dictate with no text box around | The pill opens into a glass bubble and keeps your words. **Copy** them and paste anywhere, or **Insert** them into the text box you click. Once they are in a box, the bubble dissolves back into the pill. Dictate again to add more; the x throws them away |

Wispr Slop takes Ctrl + Space for itself, so apps no longer see it (in code editors it usually
opens suggestions, and some Asian keyboard layouts use it to switch input). Ctrl + Alt + D and
the like still reach your apps (Ctrl + Alt + Space keeps write-for-me listening after you let go); Ctrl + Shift + Space is voice control. To use Wispr Flow's Ctrl + Win instead, set
`"HotkeyWin": true` and `"HotkeyKey": ""` in `%LOCALAPPDATA%\WisprSlop\settings.json`; then
Ctrl + Win + Space starts hands-free, other Ctrl + Win shortcuts cancel the dictation and go
through, and the Ctrl + Win prompt rewrite is off.

Dictated text never contains a newline, so dictating into a terminal never runs a command on
its own. You press Enter.

### From the terminal

```powershell
wslop listen                    # talk, press Enter, the text prints
wslop listen | clip             # straight to the clipboard
git commit -m "$(wslop listen)"
wslop transcribe meeting.m4a -v # files too, with timing
```

## Talk back

Wispr Slop also talks: it reads Claude Code's replies out loud and tells you when any session,
agent or project needs you. Offline; the voice runs on the CPU, so it stays out of the way of Whisper's GPU model.

| When | You hear |
|---|---|
| Claude finishes in the chat you last wrote in | A short summary: a short reply whole, a long one as Claude's own recap of the turn (or its opening sentences when there is none). **Ctrl + Alt + D** reads the full reply, cleaned up for listening, up to 500 words. When your prompt asked for an explanation ("explain this to me", "walk me through it", "samjhao"), the whole reply is read instead of a summary |
| Another session finishes | One line: "api server finished. All 42 tests pass." |
| A session needs a permission or an answer | "api server needs you. Claude needs your permission to use Bash." First in line |
| A session stops with an error | "api server stopped with an error: rate limit." |

Write or dictate in Hindi or Hinglish and Claude answers the same way; the voice reads Devanagari
with its Hindi model and Roman text in English.

**Natural speech.** Before a summary is read aloud, a small AI model on your own PC (Qwen3.5-2B,
Apache-2.0, run by llama.cpp) rewrites it the way a colleague would say it: short, casual, without
hashes or file paths, and keeping what isn't done yet. It loads when you send a prompt, uses about
1.3 GB of GPU memory and adds about 1-2 s per reply, and unloads after 3 idle minutes, so nothing
runs while you're idle. It waits for dictation and never runs alongside it. If the result looks
wrong (a new number, a dropped "not done", too long or too short) or takes more than 3 s, the summary
is read as written. English and Hinglish are rewritten; Hindi is read as written. The installer
downloads it once (about 1.3 GB); turn it off in the tray menu or with `"NaturalSpeech": false`.

While it speaks, the glass pill grows from the idle bar into a small caption widget that shows
the words as they are spoken. Click it to stop. Hold **Ctrl + Space** to dictate and the voice
stops; it never talks over a microphone that is in use.

| Keys | What it does |
|---|---|
| **Ctrl + Alt + Esc** | Stop talking |
| **Ctrl + Alt + R** | Repeat the last thing said |
| **Ctrl + Alt + D** | Read the full reply behind the last summary |
| **Ctrl + Alt + J** | Status of every session, spoken |
| **Ctrl + Alt + M** | Mute / unmute |
| **Ctrl + Alt + S** | Read the selected text in any app |

In Claude, say "catch me up" (or `/catch-up`, "kya hua?") for a spoken briefing of what needs
you, what broke, what finished and what is still running. That is the `skills/catch-up` skill.

```powershell
wback status                # what every Claude session is doing
wback say "text"            # speak now (--force speaks even when muted)
wback stop                  # stop talking
wback details               # read the full reply behind the last summary
wback translate "..."       # rewrite a rough prompt clearly with the local model
wback do "open notepad"      # voice control from text, on the window in front
wback mute                  # or: wback unmute
wback digest --since 2h     # plain-text account of recent sessions
wback ping                  # is the app running?
wback uninstall             # take the hooks out of ~/.claude/settings.json (wback install puts them back)
```

Claude Code's hooks run `wback.exe` for every event (native, about 10 ms, never blocks Claude). It
logs the event to `%USERPROFILE%\.wispr-back\events` (kept 14 days) and hands it to the app over a
named pipe. Design notes: [docs/talk-back.md](docs/talk-back.md).

Talk-back settings live in `%USERPROFILE%\.wispr-back\settings.json`:

| Key | Default | Meaning |
|---|---|---|
| `Muted` | `false` | Nothing is spoken unless you ask (shortcuts and `wback say --force` still work) |
| `Voice` | `4` | 0-4 female, 5-9 male (the tray numbers them from 1) |
| `Steps` | `10` | Smoothing steps: more sounds smoother but starts later (5 is about 0.5 s quicker) |
| `Speed` / `Volume` | `1.05` / `1.0` | |
| `MaxWords` | `500` | Longest reply read in full; then "The rest is on screen" |
| `ReadActiveReplies` | `true` | Read replies of the chat you are in |
| `ReplyMode` | `"summary"` | `"summary"`: say a short summary (full text with Ctrl + Alt + D). `"full"`: read the whole reply |
| `SummaryMaxWords` | `45` | Replies up to this many spoken words are said whole; the opening used for longer ones stops here |
| `NaturalSpeech` | `true` | Rewrite summaries into casual speech with the local model before reading them |
| `VoiceControl` | `true` | Ctrl + Shift + Space carries out spoken commands |
| `TranslatePrompts` | `true` | Ctrl + Win types the local model's developer-ready rewrite of what you dictate; off, it types what you said |
| `AnnounceOtherSessions` | `true` | One line when another session finishes |
| `AnnounceNeedsYou` | `true` | Speak permission prompts and questions |
| `AnnounceSubagents` | `false` | One line per finished subagent |
| `HoldWhileMicInUse` | `true` | Never talk over a microphone |
| `IgnoreMicApps` | `[]` | Process names whose microphone use should not pause it |
| `MirrorLanguage` | `true` | Ask Claude to answer Hindi and Hinglish prompts in kind |
| `UnloadAfterMinutes` | `5` | Free the voice's memory after this much silence |
| `Hotkey*` | see above | Shortcuts, e.g. `"Ctrl+Alt+Escape"` |

The voice is Supertonic 3 by Supertone (OpenRAIL-M licence), run with sherpa-onnx.

## Install

Needs Windows 10/11 x64, the .NET 9 SDK, and for GPU speed an NVIDIA card with the
CUDA 13 runtime (falls back to CPU otherwise). The C++ build tools make `wback` start faster
but are optional.

```powershell
.\install.ps1
```

Run it from a normal PowerShell window, not from a terminal inside the Claude desktop app.
This builds the app, `wslop` and `wback` to `%LOCALAPPDATA%\Programs\WisprSlop`, adds a Start
Menu entry, sets the app to start with Windows (untick **Start with Windows** in the tray menu to
stop that), puts `wslop` and `wback` on your PATH and starts the app (`-NoLaunch` skips that).
On first run it downloads the model (`ggml-large-v3-turbo-q8_0.bin`, 834 MB) to
`%LOCALAPPDATA%\WisprSlop\models`.

For talk-back it also:

- downloads the voice (Supertonic 3, about 145 MB, once) to `%USERPROFILE%\.wispr-back\models`,
- adds hooks to `%USERPROFILE%\.claude\settings.json` so every Claude Code session and agent
  reports to the app (the old file is kept as `settings.json.wispr-back.bak`; `-NoHooks` skips this),
- copies the catch-up skill to `%USERPROFILE%\.claude\skills\catch-up`,
- removes the old separate Wispr Back app (`%LOCALAPPDATA%\Programs\WisprBack`) if it is there.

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

**Ctrl + Win** does it without Claude: hold it, say the prompt, let go, and Wispr Slop's local model
(the natural-speech one) rewrites it as a senior developer would and types that into the box you are in,
so you check it before pressing Enter. It costs no Claude tokens. The model uses pstack's
in-your-own-words, sharpen and reframe cut down for a small model; the box gets the "Translated" and
"Done when" parts on one line, and the pill shows the "Better words" for a few seconds:

```
Intent: Know whether the deploy finished, and fix the login page on mobile.
Translated: 1. What is the status of the deploy; has it finished? 2. Fix the login page layout, which breaks on mobile screens.
Done when: The deploy status is reported, and the login page renders correctly in a 375 px wide viewport.
Better words: "looks kinda broken on my phone" → responsive layout bug
```

Turn it on or off with **Slop translator** at the top of Wispr Slop's menu (right-click the pill or the
tray icon), or `TranslatePrompts` in the settings file. When it is off, or the model has no usable
answer within 15 seconds, Ctrl + Win types what you said and the pill says why. A warm model answers in
1 to 3 seconds; from cold it first loads (about 6 seconds). It needs a discrete GPU, like natural speech.
`wback translate "..."` prints all four lines for any text.

## Voice control

Hold **Ctrl + Shift + Space**, say what to do, let go. Everything runs on your PC; no Claude tokens, no cloud.

| Say | It does |
|---|---|
| "open Chrome", "launch Spotify", "open VS Code" | Starts any app the Start menu lists (desktop and Store apps) |
| "switch to Slack" | Brings an open app to the front (opens it if it isn't running) |
| "click Send", "press the Settings button" | Clicks that control in the window in front |
| "type see you at 5", "type hello in the search box" | Types at the cursor, or into the box you name |
| "copy that", "select all", "save", "new tab", "go back", "press control shift T" | Presses the keys |
| "volume down", "mute", "lock my PC", "minimise this", "show desktop" | System actions |
| "search for flights to Goa" | Web search in your default browser |
| "go to github dot com", "open YouTube in Comet", "visit the Gmail website" | Opens the site in the browser you name (through its address bar, or by starting it), else the one in front, else your default |
| "open Comet and go to youtube.com", "select all and copy", "type hello and press enter" | Chained commands run step by step; each step waits for the window or page to finish loading and looks at the screen again |
| "open the browser, open YouTube and play a random PewDiePie video", "play the latest MKBHD video", "watch the dune trailer" | Goes straight to YouTube's results and plays one (first, random, latest, second...); a video already on screen is played from there |
| "search amazon for earbuds", "look up black holes on wikipedia", "find dosa near me on google maps", "ask ChatGPT why the sky is blue", "directions to the airport", "translate good morning to Hindi" | Opens the site's own results page (YouTube, Amazon, Flipkart, Wikipedia, GitHub, Reddit, Maps, Spotify, IMDb, Netflix, X, LinkedIn, Gmail, Drive, ChatGPT, Claude, Perplexity...). "search for X" while one of these is in front searches that site |
| "play bollywood hits on Spotify", "open Settings and turn on dark mode", "open Slack and message Rahul good morning" | Goal mode: after the first step it looks at the screen again and picks the next move, until it is done (6 steps at most). Press **Esc** to stop it. It stops before sending, buying or deleting and tells you it's ready |
| "do that again", "undo that", "switch back", "the next one" | Uses what it did in the last few minutes |
| "scroll to the top", "go to tab 3", "zoom in", "next song", "pause" | Instant key and media actions |
| "read the screen to me" | Reads the window's text aloud |
| "describe this screenshot" / "describe the screen for Claude" | Describes a copied screenshot (Win + Shift + S) or the screen, plus the exact text in it, and types that into the box you are in, so Claude gets text instead of an image |

How it stays fast and light: everyday commands match fixed rules in under a millisecond, so a command
usually finishes in 0.1 to 0.2 s. The window in front is read as text through Windows' accessibility interface
(UI Automation, what screen readers use), not as screenshots. Only commands the rules don't know, such as
"type hello in the search box", go to the local model (the natural-speech one, already loaded:
about 0.25 s; the model starts loading and reads the screen as soon as you press the keys, so most of a cold start
happens while you speak). The model can only pick controls that are on the screen. Text in images is read by Windows' own OCR on the CPU.
Describing an image uses the same model's image reader (`mmproj-F16.gguf`, 668 MB, installed beside it), loaded only
when you first describe something (about 0.7 GB more GPU memory until the model unloads after 3 idle minutes). If another window comes to the front
while it works, the text goes to the clipboard instead of being typed.

Safety: anything that can't be undone (clicking Send, Delete, Buy, Submit..., pressing Enter, Alt + F4,
closing a tab) waits on the pill until you tap Ctrl + Shift + Space again within 8 seconds. It never types into
password boxes, and a click the model picks must name something you said.
A lone word it doesn't know ("well", "um") shows "Didn't get a command" and does nothing; one-word commands
(copy, paste, undo, mute, screenshot) still work. A chained command stops when a step fails or a page doesn't load
within 10 seconds.
Limits: apps that don't expose their controls (some games and custom-drawn apps)
can only be driven with keys; descriptions come from a small 2B model, so check them on busy screens (the exact
text after "Text in it:" comes from OCR and is reliable).
Turn it on or off with **Voice control** at the top of the menu. `wback do "open notepad"` runs a
command from text.

## Credits

Whisper (MIT, OpenAI) · whisper.cpp (MIT) · Whisper.net (MIT) · NAudio (MIT) ·
Supertonic 3 (OpenRAIL-M, Supertone) · sherpa-onnx (Apache-2.0) · llama.cpp (MIT) · Qwen3.5-2B (Apache-2.0, Qwen).
The skill builds on ideas from the MIT-licensed pstack skills by Lauren Tan.
Voice control's goal mode, site shortcuts and safety words follow ideas from OpenSky (Abhishek764/opensky, MIT) and
Freefall (walidboulanouar/freefall, MIT).
