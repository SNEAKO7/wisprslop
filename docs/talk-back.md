> **Update 2026-12-16:** talk-back now ships inside Wispr Slop as one app with one install; the glass pill shows live captions of what is being said. The plan below is from when it was a separate app called Wispr Back.

# Wispr Back: plan

Wispr Slop listens. Wispr Back talks back.

Wispr Back reads Claude's replies aloud, tells you when a session finishes or needs you, and gives you a spoken catch-up of chats you missed. It speaks English, Hindi and Hinglish, mirroring the language you wrote in. Free, local, CPU-only, built to stay out of the way of Wispr Slop's GPU model.

Status labels used below: **checked** means measured or run on this PC on 2026-12-15; **not verified** means designed but not yet run.

## 1. What it does

| You want | What happens |
|---|---|
| Hear the reply in the chat you are working in | When Claude finishes a turn, the reply is cleaned for the ear (no code, paths, ids, links, tables read cell by cell) and read aloud. |
| Know what other sessions and agents are doing | Other sessions get one short line: "wispr-slop finished: both repos are pushed." Permission prompts, questions and errors are announced first. |
| Catch up on long chats you missed | Say or type "catch me up" in any Claude session. The `catch-up` skill reads a compact digest of every session and Claude answers in a short spoken briefing, which Wispr Back reads out. |
| Status at a glance, no LLM | `Ctrl + Alt + J` speaks a rule-based board: what needs you, what is working, what finished. |
| Talk back | Hold `Ctrl + Space` (Wispr Slop) and answer. Speech stops the moment a microphone opens. |
| Hindi / Hinglish | Write in Hinglish or Hindi and Claude answers in the same language; the voice switches to Hindi pronunciation for Devanagari text. |
| Anything else on screen | `Ctrl + Alt + Space` reads the selected text in any app (Claude chat tab, browser, PDF). |

## 2. Research: what already exists

Open source (read their code or READMEs, 2026-12-15):

- **Heard** (heardlabs/heard, Apache-2.0, macOS): hooks (Stop, PreToolUse, PostToolUse, UserPromptSubmit) send events to a local daemon over a socket; the daemon queues and speaks with Kokoro, ElevenLabs or Speechify. Priority queue of 5, routine lines dropped first, one progress line per repo per 25 s, mic-active barge-in, paths collapsed to file stems.
- **VoiceMode** (mbailey/voicemode): MCP `converse` tool with local Whisper and Kokoro servers. Two-way, but the model has to call the tool; it does not read normal replies.
- **cc-speak, claude-speak, claude-code-tts, read-aloud, local-claude-tts, it-speaks**: Stop hook plus Kokoro (Python or Kokoro-FastAPI); some summarise long replies, one stops speaking when you dictate.
- **agent-tts** (Windows): one voice per agent, but cloud voices only (xAI, ElevenLabs, Cartesia).

Paid:

- **Heard Power** ($24-30/month): cloud voices, push-to-talk assistant, "Catch me up", phone calls.
- **Agent Callout**, **ByteVoice**, **DashVox**, **AgentsRoom Read Aloud**: macOS/iOS or cloud TTS; AgentsRoom's Read Aloud synthesises on its server and offers 10/30/60-second AI summaries.


## 3. Claude Code hook data (checked)

Claude Code 2.1.336 is installed. A `claude -p` run with logging hooks recorded `SessionStart{source}`, `UserPromptSubmit{prompt}`, `MessageDisplay{turn_id,message_id,index,final,delta}`, `StopFailure{error,last_assistant_message}` and `SessionEnd{reason}`. The official reference adds `Stop{last_assistant_message,background_tasks}`, `SubagentStop{agent_type,agent_id,last_assistant_message}`, `Notification{message,notification_type}` (permission_prompt, idle_prompt, agent_needs_input, ...) and `"async": true` for command hooks.

The CLI's own sign-in has expired ("this login reached its time limit"), so nothing may depend on `claude -p` until you run `claude auth login`.

Global hooks in `~/.claude/settings.json` fire for every Claude Code session on this PC: desktop app Code tab (the translator hook fires there, checked), CLI, IDE extensions, subagents, side sessions and scheduled runs. They do not exist for the plain Chat tab or cloud sessions; the read-selection shortcut covers those.

## 4. Voice engine (checked)

All engines run through sherpa-onnx 2.0.4 (Apache-2.0) from C#. Same 59-word English paragraph, i7-12650H, Balanced power plan, CPU only:

| Engine | Threads | Load | Real-time factor | Memory loaded / peak | Whisper round trip |
|---|---|---|---|---|---|
| Kokoro v1.0 fp32 (333 MB) | 4 | 1.5 s | 0.96 | 479 / 582 MB | drops unknown words ("repos", "CPU", "GPU", "milliseconds", "verified") |
| Kokoro v1.0 fp32 | 2 | 1.5 s | 1.35 (slower than real time) | 480 / 583 MB | same |
| Kokoro v1.0 int8 (126 MB) | 2 / 4 | 1.7 s | 2.9 / 3.1 | 285 / 520 MB | same |
| **Supertonic 3 int8 (122 MB)** | **2** | **0.65 s** | **0.12-0.23** | **197 / 387-413 MB** | **word-perfect (voice 5); Hindi and mixed script near-perfect** |
| Supertonic 3 int8 | 4 | 0.7 s | 0.31 | 198 / 415 MB | |
| Kitten mini 0.8, Piper hi_IN, Kokoro Hindi | 2 | | no audio | | the C# package has no espeak frontend; these need a separate phonemizer package |

Decision: **Supertonic 3, 2 threads, one engine for all three languages.** It is character-based, so it never drops an unknown technical word, and it covers 31 languages including Hindi. Kokoro would need an extra phonemizer to stop dropping words and is slower than real time on this CPU. Pitch measurement puts voices 0-4 as female (162-199 Hz) and 5-9 as male (90-131 Hz); default voice 7.

Hinglish: Roman-script Hinglish read with the English front end came back as "Dono repos private hain. Main ek stop hook ad kia hai..." (understandable); mixed script (Hindi words in Devanagari, English words in Latin) with the Hindi front end came back almost word for word. So Roman Hinglish is read with `lang=en`, Devanagari or mixed text with `lang=hi`.

Supertonic only reports audio when a whole call finishes (first audio 1.7-2.8 s for a paragraph), so Wispr Back synthesises one sentence at a time and plays sentence 1 while sentence 2 is being made.

## 5. Architecture

```
Claude Code (any session, any agent)
  └─ hooks in ~/.claude/settings.json ──► wback.exe hook   (tiny console app, exits in milliseconds)
                                             ├─ appends the event to %USERPROFILE%\.wispr-back\events\YYYY-MM-DD.jsonl
                                             ├─ UserPromptSubmit only: prints a language instruction when you wrote Hindi/Hinglish
                                             └─ sends the event to \\.\pipe\wispr-back (skipped if the app is not running)
WisprBack.exe (tray app, autostart)
  ├─ SessionBoard   sessions, labels (git repo name or title), state, last reply, language
  ├─ Narrator       what to say for which event, priorities, cooldowns, drops
  ├─ SpeechText     markdown → words for the ear, per language
  ├─ Speaker        Supertonic via sherpa-onnx, sentence pipeline, NAudio playback, idle unload
  ├─ Barge-in       microphone in use (Core Audio capture sessions), new prompt, Interrupt event
  ├─ Hotkeys        stop, repeat, status, mute, read selection
  └─ Capsule UI     glass capsule at the top centre while speaking; tray menu
catch-up skill  ──► wback digest  (event log) ──► Claude writes the briefing, which is then read aloud
```

Why a separate console exe for hooks: Claude starts a new process for every hook. A tiny console exe with nothing loaded starts in tens of milliseconds, and `"async": true` means Claude never waits for it. If Wispr Back is closed, the hook still logs the event, so catch-up stays complete.

Why `%USERPROFILE%\.wispr-back` and not `%LOCALAPPDATA%` (checked): the Claude desktop app is an MSIX package, and hooks it starts see a private copy of `%LOCALAPPDATA%`, so the tray app and the hooks would not see the same files. The user profile folder is not redirected (the same reason `~/.claude` works).

Why Core Audio for the microphone (checked): Windows' microphone privacy record (CapabilityAccessManager) did not list Wispr Slop while it was recording, so Wispr Back asks Core Audio which capture sessions are active instead. It checks only while it has something to say: before speaking (it waits up to 30 minutes for the microphone to close) and every 120 ms while speaking (it stops, and Ctrl+Alt+R repeats).

## 6. What gets spoken

- **Foreground session** (the one with your most recent typed or dictated prompt): the whole final reply, cleaned, up to 500 words, then "The rest is on screen."
- **Other sessions**: "<project> finished: <first sentence>."
- **Needs you** (permission prompt, a question from an agent, elicitation): "<project> needs you. <message>", first in the queue. Idle reminders are not spoken.
- **Errors** (StopFailure): "<project> stopped with an error: <error>."
- **Subagents**: logged and shown in status; spoken only if you turn it on.
- **Turns started by automation** (task notifications, scheduled runs): one short line, never the full reply.
- **Skipped**: the slop-translator's "Translated:" and "Better words:" lines, "Sources:" lists, code blocks (replaced by "There's a PowerShell snippet on screen."), hashes, ids, URLs (domain only) and long paths (file name only).

## 7. Languages

`wback hook` detects the language of each prompt you send: Devanagari → Hindi; Roman text with Hindi function words (hai, nahi, kya, karna, ...) → Hinglish; otherwise English. For Hindi and Hinglish it adds one instruction to that turn: answer in the same language and script, keep code, commands, file names and technical terms in English. The voice picks the Hindi front end for Devanagari text and the English one for Roman text. English prompts get no extra instruction.

Wispr Slop must transcribe Hindi for spoken Hindi prompts to work: its Whisper language setting needs to be `auto` (or `hi`) rather than `en` (to check tomorrow).

## 8. Shortcuts

| Keys | Action |
|---|---|
| `Ctrl + Alt + Esc` | Stop talking (and drop what was queued for that session) |
| `Ctrl + Alt + R` | Repeat the last reply |
| `Ctrl + Alt + J` | Status of every session |
| `Ctrl + Alt + M` | Mute / unmute |
| `Ctrl + Alt + S` | Read the selected text in any app (`Ctrl + Alt + Space` was already taken on this PC) |
| Any microphone in use, e.g. Wispr Slop's `Ctrl + Space` | Stops speech within about 0.1 s; queued speech waits until the microphone closes |

## 9. Hardware budget (targets; checked where marked)

- GPU: none (checked: engine runs on CPU).
- CPU: 2 synthesis threads, below-normal priority, only while speaking; no polling when idle.
- Memory (checked, private bytes): 118 MB idle without the voice; about 310 MB with it loaded; up to about 570 MB after a long reply (the ONNX runtime keeps its buffers); back to about 250 MB once the voice unloads after 5 idle minutes (checked with the 1-minute setting).
- Hook (checked): about 5 to 10 ms of work on top of starting a process; all events except UserPromptSubmit are async, so Claude never waits.
- First audio (checked): 0.8 to 1.3 s with the voice loaded, about 2.3 s when it has to load first. The voice is loaded while Claude is still thinking, as soon as you send a prompt.

## 10. Phases

Status 2026-12-16: phases 1 and 2 are built, tested (49 unit tests, silent end-to-end runs) and pushed. Not yet installed: the installer changes global Claude settings, startup and PATH, so it waits for a go-ahead.

1. Engine, text cleaner, hooks, tray app, capsule, hotkeys, barge-in, event log, installer. Tests for the cleaner, language detection, hook parsing and narrator rules; TTS→Whisper round trip.
2. Catch-up skill and `wback digest` over the event log.
3. Later, if wanted: "reply after an update" (listen for a few seconds after an announcement and route the answer to that session), smart summaries through Claude Haiku (needs `claude auth login`), per-project voices.

## 11. Open questions

1. Name: "Wispr Back" is a working name.
2. Default voice: 7 (male, deep). Voices 0-4 are female, 5-9 male.
3. Full replies are capped at 500 words. Higher, lower, or no cap?
4. Should Wispr Slop switch its Whisper language to `auto` so Hindi dictation works?
