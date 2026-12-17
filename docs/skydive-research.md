# Skydive research, and what Wispr Slop should take from it

Researched 2026-12-17 from public web pages only (nothing downloaded or installed).

Every claim is tagged with its source:

- **[doc]**: OpenAI's own pages (launch post, Help Center, system-card addendum, API docs).
- **[press]**: press coverage or third-party write-ups, including staff quotes they relay.
- **[inf]**: my own inference, which no source states.

Claims about our own code are marked **[code, checked 2026-12-17]**. They come from reading the files named next to them.

Some pages could not be read and were not used: TechRepublic, AppleInsider and Forbes returned 403, and 9to5Mac and The Next Web failed TLS. Their claims appear here only where another source repeats them.

---

## 1. What Skydive is

- Skydive is a computer-control mode in the ChatGPT desktop app, macOS only. You type or speak a request and it clicks, types and moves between apps for you. It launched 2026-12-14. **[doc]** https://openai.com/index/meet-skydive/
- It requires macOS 26 or later. It is included with Pro 100/200/500 (outside the EEA, UK and Switzerland) and with Business Premium seats. Plus does not get it. **[doc]** https://help.openai.com/en/articles/20001745-using-skydive-on-your-mac
- It descends from **Sky** by Software Applications Inc., the team behind Workflow/Shortcuts. OpenAI acquired that company on 2025-10-23 to bring Sky's "floats over your desktop" Mac experience into ChatGPT. **[doc]** https://openai.com/index/openai-acquires-software-applications-incorporated/

## 2. How it works

### 2.1 Perception: what it captures

- **Live video of the whole desktop instead of repeated screenshots.** The model sees the screen continuously, including while its own actions run. **[doc]** https://openai.com/index/meet-skydive/ (the same point is made in https://www.macstories.net/stories/openais-skydive-redefines-computer-use-again/ **[press]**)
- **Frame rate and resolution are not published.** No source states them. **[press]** https://vanja.io/chatgpt-skydive/ and https://agentspulse.github.io/tutorials/openai-skydive/
- **Accessibility tree: unknown.** Setup asks for Screen Recording so Skydive can "see the screen and find app controls". It separately asks for Accessibility (or "Device Control and Data Access") so it can click and type. **[doc]** https://help.openai.com/en/articles/20001745-using-skydive-on-your-mac
  - My reading: Accessibility is at least the input-injection channel, and finding targets is described as vision. Whether it also reads the accessibility tree is not stated. **[inf]**
- **A source conflict:** the GPT-6.1 Terra system-card addendum says Skydive acts from screenshots of the desktop, and its red-team workspaces used "full screenshot trajectories". **[doc]** https://deploymentsafety.openai.com/gpt-6-1-terra/skydive and https://deploymentsafety.openai.com/gpt-6-1-terra/safeguards-for-skydive
  - "Video" probably means a high-rate frame stream rather than a different kind of input. **[inf]**
- **Background windows and extra monitors can be seen.** There are no on-device blackout zones. **[press]** https://venturebeat.com/orchestration/openai-unveils-skydive-a-persistent-audio-visual-agent-that-controls-your-entire-computer-by-voice-in-near-realtime

### 2.2 Model and voice pipeline

- **Model.** The model is GPT-6.1 Terra, the same model as ChatGPT's earlier computer use. OpenAI has no near-term plan to let other models drive Skydive. **[press]** (MacStories, VentureBeat). The launch page says only "GPT-6 family" and uses Terra as the speed baseline. **[doc]**
  - Latent Space describes it as "a fast continuous-streaming model based on GPT-6.1 Terra". **[press]** https://latent.space/p/ainews-template-substack-style-6ccd999f58f86e89/
  - Their account is that OpenAI rebuilt both the inference stack and the desktop connector. **[press]** https://dev.to/axrisi/openai-skydive-on-macos-26x-speed-27hwk-quotas-and-terra-red-team-numbers-5fj4
- **Speech has no separate transcription step.** Microphone audio goes into the model directly as audio tokens. **[doc]** (launch page)
  - It can react to non-speech sounds such as a finger snap. **[press]** (MacStories)
- **Transport is WebRTC**, according to an OpenAI engineer cited by Latent Space. **[press]**
- **Input mode.** You can switch between voice and typing mid-session with Cmd+D. **[doc]** (Help Center)
- **Listening.** While the mic is on, listening is continuous, and background listening counts against usage. **[doc]** (Help Center)
  - VentureBeat reports there is no push-to-talk and that the system "can usually tell" when it is being addressed. **[press]**
  - The Help Center does not describe how it decides this. **[doc]**
- **Where it runs: in the cloud.** Video and audio are streamed to the model, so this is cloud processing. **[inf]** (vanja.io draws the same conclusion)

### 2.3 Acting: execution and targeting

- **What it does.** It clicks, types, scrolls and navigates apps. It cannot do pinch or zoom gestures. **[doc]/[press]** (launch page, MacStories)
- **Fastest mode** reaches about 300 clicks per minute. **[press]** (Latent Space; agentspulse, citing the livestream)
- **Action speed** (Deliberate / Balanced / Fast) controls only cursor and typing speed. It is separate from **Model speed** (Default / Fastest). **[doc]** (Help Center)
- **How it picks targets (coordinates or element references) is not published.** **[press]** (agentspulse, VentureBeat)
- **Guidance vs action.** Ask "where is…" and it draws pointers and text on an overlay. Ask "do…" and it uses its own cursor. **[doc]** (Help Center)
  - Overlays include circles, callouts and notes, and custom UI drawn over apps. **[doc]/[press]**
- **The predecessor CUA/Operator** worked differently: it took screenshots into context, reasoned step by step, and acted with a virtual mouse and keyboard. It used no OS APIs, and its OSWorld score was 38.1%. **[doc]** https://openai.com/index/computer-using-agent/
- **The current computer-use API** returns batches of actions (`click`, `type`, `keypress`, `scroll`, `wait`…), which run in order before the next screenshot. **[doc]** https://developers.openai.com/api/docs/guides/tools-computer-use
  - OpenAI's separate browser toolset instead returns "labeled elements with refs", that is, structured page reads. **[doc]** (same page)
  - So OpenAI itself uses element references where structure exists. **[inf]**
- **Sky (the predecessor app) read window contents through macOS technologies, "not just OCR".** It acted through built-in tools plus user tools written in AppleScript, shell or Shortcuts. **[press]** https://www.macstories.net/stories/sky-for-mac-preview/
  - Its tools were phrase-triggered and each combined a prompt with a script.
  - It avoided reasoning models on purpose, to keep answers to a few seconds.
  - The user confirmed each multi-step task, step by step.

### 2.4 Intents and interaction

- **Kinds of commands shown in demos:** open apps, search the web, write and preview HTML, build a Shortcut, shop on Target, arrange windows, write emails. **[press]** (MacStories, MacDailyNews)
- **It starts before you finish.** "Skydive can start acting before you finish speaking, and you can give new instructions mid-task." **[doc]** (Help Center; launch page)
- **Planning and progress checks: no mechanism is published.** **[press]** (VentureBeat)
  - Continuous video stands in for an explicit verify step, because the model watches the result of each action. **[inf]**
- **Ambiguity handling: not documented.** **[inf]** It is absent from the Help Center and the launch page.
- **Confirmation.** It "pauses for a few seconds and asks for review" before consequential actions such as sending a message or permanently deleting files. **[doc]** (launch page)
  - Mass deletion is slowed or refused. **[press]** (MacStories)
  - CUA was trained to confirm before side effects (orders, email) and to hand control back on sensitive sites. **[doc]** (CUA page)
- **The user always wins.** "User input takes priority over agent input." Moving the mouse takes control back. **[doc]** (launch page)
  - The Help Center adds that moving the mouse or typing *can* pause Skydive, that some actions may continue, and that it may take the pointer back once you stop moving. **[doc]**
  - To stop: the Stop button, Esc twice within 1 second, or the shortcut. Esc can clear a text draft, so use Stop when a text cursor is blinking. **[doc]**
- **Barge-in.** You can interrupt mid-action by voice or text. **[press]** (Latent Space)
- **Feedback while it works:**
  - Overlay annotations, and answers shown as on-screen text "faster to iterate on than turn-by-turn voice". **[doc]** (launch page)
  - A blue orb indicator. **[press]** (MacStories)
- **Custom instructions** (for example, "preferred email app") are set in Skydive settings. **[doc]** (Help Center)

### 2.5 Time and context

- **OpenAI's claim.** Processing video and audio together gives the model an understanding of "the passage of time". **[press]** (VentureBeat; vanja.io attributes it to OpenAI)
  - **How it does this is not published.** **[press]** (vanja.io, Latent Space)
- **Settling.** OpenAI says Skydive waits for apps and websites to respond, as a person would, and that slow apps are now the bottleneck. **[doc]** (launch page "Limitations"; MacStories)
  - With a frame stream, "wait for the spinner to stop" is something the model sees, not a fixed sleep. **[inf]**
- **Memory.** It shares ChatGPT's memory engine. **[press]** (MacStories). The launch page does not describe a memory feature. **[doc]**
  - The Help Center says it "only sees what's on screen at that moment". **[doc]**
- **Long sessions.** It can run for hours; one executive reportedly runs it all day. **[press]** (VentureBeat, MacStories)
  - A live session's adaptation was observed. After about 13 minutes it correctly told apart two speakers it had first confused. **[press]** (Latent Space)
  - That points to in-context accumulation over a long-running stream, not a separate memory store. **[inf]**
- **References like "that" or "do the same for the next one": nothing is published.** **[inf]** In a continuous-context model these resolve naturally from the stream history.

### 2.6 Latency: what makes it feel fast

- **Speed claims:**
  - Response time ("seeing new information and clicking") is 17× faster on Default and 26× faster on Fastest than earlier ChatGPT computer use. **[doc]**
  - On OSWorld 2.1, a task takes about 2 minutes instead of 11, at similar accuracy (more than 5× end to end). **[doc]**
- **Where the speed comes from:**
  - No screenshot-act-verify round trips.
  - Streamed video plus native audio into one realtime model.
  - Acting on the first step while the user is still talking. **[doc]/[press]** (launch page, MacStories, VentureBeat)
- **Reaction time.** It was reportedly faster than the median human reaction of 273 ms in a reaction test. **[press]** (Latent Space)
- **Feedback channel.** Short on-screen text instead of spoken replies is described as faster to iterate on. **[doc]**
- **Turn detection in OpenAI's Realtime API**, which may share the realtime stack. **[inf]**
  - `semantic_vad` scores whether the user's words sound finished, and waits longer if not. Its `eagerness` setting trades speed against cutting the user off.
  - `server_vad` uses `silence_duration_ms` and `prefix_padding_ms`.
  - **[doc]** https://developers.openai.com/api/docs/guides/realtime-vad

### 2.7 Safety and privacy

- **Two-tier synchronous safeguards.** They run on every response and action, and can block before execution. **[doc]** https://deploymentsafety.openai.com/gpt-6-1-terra/skydive
  - Tier 1 is fast probes (bio, cyber, misalignment, auto-review), described in press as reading model activations.
  - Tier 2 is a lower-latency reasoning monitor.
  - Tier-2 recall: bio 95.3%, cyber 90.3%, misalignment 99.6%. **[doc]**
- **Red-team results.** Of 24 retested human findings, 6 still reproduced fully and 2 partially. **[doc]** (as summarized by dev.to; the addendum gives 16 of 24 not reproduced)
- **Retention.** Video and audio are not retained or trained on. If a check is flagged, OpenAI may keep a transcript, a text summary of the screen and an action log, for 30 days per VentureBeat. **[doc]/[press]**
- **Permissions.** Screen Recording, Accessibility and an optional mic, all revocable in System Settings. **[doc]**
- **Prompt injection.** The CUA lineage treats screen content as untrusted and uses a monitor that pauses on suspicious content. **[doc]** (CUA page)
  - The computer-use guide adds: screen content must never grant permission, and typing sensitive data counts as transmission. **[doc]**
  - No source found evaluates injection specific to Skydive's video stream. **[press]** (vanja.io)

## 3. What is unknown

These points were not published in anything I could read:

- Frame rate, resolution and compression of the video stream. Whether it is true video or a fast screenshot feed (see the conflict in 2.1).
- Whether the accessibility tree is read, and how targets are chosen (pixel coordinates or element references).
- The planner design: whether there is an explicit plan, step verification, or retry policy.
- How it decides the user is addressing it without push-to-talk. Whether it uses semantic VAD.
- How "passage of time" and long-session context are represented (raw stream context, summaries, or memory writes).
- How ambiguity is handled (asking vs guessing). The exact list of actions that pause, beyond send and delete.
- Model size and inference hardware. Latency in milliseconds; only multipliers are published.

## 4. What transfers to a 4 GB local Windows box

These are my judgements **[inf]**. Facts about our code were **[code, checked 2026-12-17]**.

**Does not transfer:**

- *Continuous video into the model.* A 2B model on 4 GB cannot look at frames continuously. Vision is our slowest path, and today switching to it restarts llama-server with the image reader and a bigger context.
  - Evidence: `SpokenRewriter.cs`, the comment "Replaces any server with a new one; vision adds the image reader and a bigger context".
- *Native audio tokens.* There is no local audio-in LLM that fits next to Whisper on 4 GB.

**Transfers:**

- **Acting before speech ends.** Prefill and decode work can start before the key is released.
- **Watching while acting.** We can do this cheaply with UI Automation (UIA) events and a small region diff, running only while a task is active.
- **User-priority interrupt.**
- **Pause-before-send.**
- **Overlay pointers.**
- **A text-only session timeline.** This plays the role that video history plays for Skydive.

**Current pipeline facts [code, checked 2026-12-17]:**

- **Whisper** runs after key release. It uses **beam search with beam size 5**, no context and flash attention on GPU.
  - Evidence: `src/WisprSlop/Core/Transcriber.cs`, `WithBeamSearchSamplingStrategy(b => b.WithBeamSize(5))`.
- **The command picker** sends a fixed prefix (system prompt plus 8 few-shot pairs), then `Command: {said}\n{screen}` as the last message. It uses `cache_prompt = true`, `temperature 0`, and `json_schema` with `target` as a free string (maxLength 40).
  - Evidence: `src/WisprSlop.TalkBack/SpokenRewriter.Command.cs`.
  - Because the command comes *before* the screen text, none of the screen tokens can be prefilled until the transcript exists.
- **llama-server** runs with `-np 1 -t 2 --reasoning off --cache-ram 0`, all layers on GPU.
  - Evidence: `SpokenRewriter.cs` around lines 439–444.

---

## 5. Ranked list of what to build

Ordered by (1) faster response, (2) accuracy, (3) understanding the flow of time.

- **Effort:** XS is under half a day, S is about a day, M is 2–4 days, L is 1–2 weeks.
- **Resource cost** is extra cost on top of today's.

Every item is my design **[inf]**. Each is grounded in the Skydive or OpenAI behaviour it mirrors.

### 0. Command test set (do this first; it is how every other item is judged)

- **What the user gets:** accuracy numbers instead of guesses. Without them, the speed changes below (greedy decoding, prompt reorder) cannot be checked for accuracy loss.
- **How:** record about 150 real utterances (WAV) with the UIA snapshot captured at the time and the expected action JSON. Include one-word commands (copy, mute, screenshot, undo), compound commands, "open Chrome and go to …", "that / again / the next one", and noise.
  - Add a CLI mode in `WisprSlop.Cli` that replays them and reports two things: (a) transcript word error rate, and (b) whether the action matches exactly, plus p50/p95 latency for each stage.
  - Mirrors OpenAI's practice of quoting OSWorld accuracy alongside speed. **[doc]**
- **Effort:** S. **Cost:** none at runtime.

### Speed

#### 1. Start working while the key is held (speculative prefill)

- **What the user gets:** after release, the model only has to read about 10 new command tokens instead of the whole window list. A command decision of about 0.5 s should drop to roughly the decode time **[inf, measure with #0]**. This is our version of Skydive "acting before you finish speaking". **[doc]**
- **How:**
  - At key-down, snapshot UIA, which `Desktop.cs` already does for commands.
  - Reorder the last message to `{screen}\nCommand: {said}`.
  - Immediately POST the prefix plus screen to llama-server with `n_predict: 0` / `max_tokens: 0` and `cache_prompt: true`. That fills the KV cache while the user is still talking.
  - On release, send the full request. llama.cpp reuses the matching prefix.
  - If the server is cold, start it at **key-down** rather than after the transcript. This hides most of the about 5 s cold start behind speech time.
- **Effort:** S. **Cost:** none extra; the same tokens, just earlier. It needs only one slot (`-np 1` is fine because the warm request ends before the real one).

#### 2. Transcribe in chunks while speaking, and act on the first clause early

- **What the user gets:** the transcript is ready about when the key is released, instead of 1–2 s later. For "open Chrome and go to youtube.com", Chrome starts launching while you are still saying "go to youtube". This mirrors Skydive starting the first step early. **[doc]**
- **How:**
  - While the key is held, run a voice-activity detector on the mic stream: Silero VAD ONNX on the CPU, about 1 ms per 30 ms frame **[inf]**, or the existing RMS gate.
  - At each pause of 300 ms or more, transcribe the finished chunk. Pass the earlier chunk's text as the prompt so wording stays consistent.
  - On release, transcribe only the tail.
  - Run the regex rules on each *finished* chunk. If a chunk is a complete, safe, reversible step (open/switch an app, open a URL, volume), run it immediately. The remaining chunks queue as later steps.
  - Never run early anything that is destructive, `type`, or `key`.
- **Effort:** M. **Cost:** GPU is busy in short bursts during speech instead of once afterwards; the total is about the same. VAD on the CPU is negligible.

#### 3. Greedy decoding for command mode

- **What the user gets:** faster Whisper on short commands. Beam size 5 runs about five decoder hypotheses **[inf]**.
- **How:** use the greedy strategy when the clip is a command (the Ctrl+Shift+Space path) and keep beam 5 for long dictation. Keep it only if #0 shows no word-error-rate loss on commands. The vocabulary prompt already covers app names.
- **Effort:** XS. **Cost:** lower.

#### 4. Instant acknowledgement in the pill

- **What the user gets:** the app feels responsive even when the action itself is slow. Skydive uses short on-screen text and overlays rather than speech. **[doc]**
- **How:**
  - The moment a rule or the model picks an action, show "Opening Chrome…" or "Clicking Send" in the pill, with a soft click sound.
  - Speak only results that need reading, or failures.
  - Use TTS sparingly, because TTS start-up itself adds delay.
- **Effort:** XS–S. **Cost:** none.

#### 5. Grow the instant (no-model) path with an app and site index

- **What the user gets:** most everyday commands never touch the LLM: open/switch app, open site, browser tab actions, media and volume.
- **How:**
  - At startup, and on a filesystem watcher, build an index of Start-menu `.lnk` files, `shell:AppsFolder` UWP apps, and running windows (process name plus title), with spoken aliases ("comet" → Comet browser, "chrome" → Google Chrome).
  - "open X" and "switch to X" use fuzzy match plus a confidence threshold, and fall back to the LLM only below it.
  - "go to / open <site>" becomes a URL launch with the preferred browser, or Ctrl+L, type, Enter when a browser is already in front.
  - Store preferences such as preferred browser and email app in a small user file, like Skydive's custom instructions. **[doc]**
- **Effort:** S–M. **Cost:** a few hundred KB of RAM. The index refreshes only on events.

### Accuracy

#### 6. Act, wait for the screen to settle, then check (one retry)

- **What the user gets:** compound tasks stop failing silently. This is the fix for "open the Comet browser and open a website". Skydive gets this by watching continuously **[doc]**; we get it cheaply.
- **How:** after each step, wait for the expected UIA event, then confirm the step actually happened:

  | Step | Event to wait for | Check |
  |---|---|---|
  | open/switch | foreground window from the expected process (`EVENT_SYSTEM_FOREGROUND`) | that process's window is in front |
  | type | focus change on the target edit | the edit's `ValuePattern.Value` contains the typed text |
  | click | `StructureChanged` / `Invoked` event | an event arrived |

  - "Settled" means no UIA structure or property-change events for 250 ms (cap 5 s for app launch, 2 s otherwise).
  - If the check fails: retry once with a fresh snapshot, then say "That didn't work: <reason>".
  - Subscribe to UIA events only while a task runs.
- **Effort:** M. **Cost:** only during tasks; idle cost is zero.

#### 7. Look at the screen again before every step of a compound command

- **What the user gets:** step 2 targets the window that step 1 opened, not the window that was in front when you spoke.
- **How:** the step splitter (already in progress) produces steps. For each step, after #6 reports settled, take a **new** UIA snapshot and then pick the action (rule first, LLM second). The CUA and computer-use API loop works the same way: act, then new observation. **[doc]**
- **Effort:** S once #6 exists. **Cost:** one UIA walk per step, about 50–150 ms **[inf]**.

#### 8. Let the model choose only targets that exist

- **What the user gets:** no invented control numbers or app names.
- **How:**
  - Build the `json_schema` for each request. `target` becomes an `enum` of the listed numbers (`"1".."N"`) plus `""`, and for open/switch, the indexed app names.
  - Use `anyOf` per action so `click` requires a number and `open` requires an app.
  - llama.cpp already enforces the schema. **[code, checked 2026-12-17]** It currently has only `maxLength`.
- **Effort:** XS–S. **Cost:** none. Grammar compile per request is milliseconds **[inf]**.

#### 9. Better control list: ranked, filtered, acted on through UIA

- **What the user gets:** the right button even in busy windows, and clicks that do not depend on pixel coordinates.
- **How:**
  - Before the 50-item cap, drop controls that are offscreen, disabled or have no name. Rank the rest by fuzzy overlap with the command words, put the focused element first, and add control type and AutomationId.
  - Act through UIA patterns (Invoke, Value, Toggle, ExpandCollapse, SelectionItem) where available, and fall back to a synthetic click at the element's centre.
  - OpenAI's browser toolset also prefers "labeled elements with refs" over pixels when structure exists. **[doc]**
- **Effort:** S–M. **Cost:** negligible.

#### 10. Say "didn't get that", and ask with numbers when it is ambiguous

- **What the user gets:** no wrong action on unclear commands. One-word commands keep working through rules (copy, mute, screenshot, undo).
- **How:**
  - `none`, or a low-confidence pick, leads to a spoken or pill message "Didn't get a command".
  - If two or more controls match equally, draw numbered badges on their UIA bounding rectangles with a transparent click-through overlay window, and listen for "two". This is like Skydive's pointer overlays **[doc]** and Windows Voice Access numbers.
  - "Where is X?" draws a ring around X instead of clicking it, like Skydive's guidance mode. **[doc]**
- **Effort:** M. **Cost:** the overlay exists only while shown.

#### 11. Pause before risky actions, and stop the moment the user acts

- **What the user gets:** safety without slowness, matching Skydive's rules. **[doc]**
- **How:**
  - Keep the confirming tap for delete, close-without-save, and anything irreversible.
  - For "send" (Enter in a chat app, a Send button), show a 2–3 s "Sending… (Esc to cancel)" countdown.
  - Use the existing low-level hooks (`HotkeyHook.cs`): any physical mouse move or key press while a plan runs cancels the remaining steps. Esc twice stops.
  - Treat on-screen text as data. Text on the screen can never confirm an action. **[doc]** (computer-use guide)
- **Effort:** S. **Cost:** none.

### Flow of time

#### 12. Session timeline: short-term memory for "that", "again" and "the next one"

- **What the user gets:**
  - "do that again"
  - "undo that"
  - "the next one"
  - "go back"
  - "close it"
  - "what did I just open"

  These work like a person who remembers the last few minutes. Skydive gets this from its stream context **[press/inf]**. We keep a small text log.
- **How:**
  - Keep a ring buffer of about 20 entries. Each holds:
    - the time
    - what was said
    - the action JSON
    - the resolved target (name, control type, AutomationId, window title, process)
    - the result (ok, failed and why)
    - the foreground window before and after
  - Expire entries after about 5 minutes idle.
  - **Deterministic resolver first:**
    - "again/repeat" replays the last action on the current screen.
    - "undo that" uses an inverse table: type → Ctrl+Z, volume_up → volume_down, open → close that window, switch → switch back.
    - "the next one / previous one" takes the next or previous sibling of the last target, with the same control type in the same parent.
    - "it / that window" means the last target or last opened window.
  - Otherwise, add a 3–5 line `Recent:` block to the LLM prompt, oldest first with relative times ("12 s ago: clicked 'Inbox' in Outlook"). Place it **after** the cached prefix so caching still works.
- **Effort:** M. **Cost:** a few KB of RAM and about 100–150 prompt tokens.

#### 13. Focus and foreground history, driven by events with no polling

- **What the user gets:**
  - "switch back"
  - "go to the previous app"
  - typing into the **last active text box** when nothing is focused (the user's separate request; `TypingTarget.cs` is the start of it).
  - knowing what the user was doing before the hotkey.
- **How:**
  - Use `SetWinEventHook` for `EVENT_SYSTEM_FOREGROUND` and `EVENT_OBJECT_FOCUS`, out of context.
  - Keep the last 10 foreground windows (HWND, process, title, time) and the last focused *editable* element per window.
  - Ignore our own pill and overlay windows.
- **Effort:** S. **Cost:** close to zero; callbacks only on focus changes.

#### 14. Notice when the screen has finished changing

- **What the user gets:** no clicking before a page has loaded, and no long fixed sleeps. This is the practical version of Skydive's "understanding of the passage of time" and "waits for apps like a person". **[doc]/[press]**
- **How:**
  - Use #6's UIA quiet period, *plus*, for browsers and other apps that do not raise UIA events well, a frame-difference check on a downscaled window capture (for example 160×90 grayscale via `PrintWindow`/BitBlt every 100 ms).
  - "Settled" means two consecutive differences below the threshold, or a browser busy signal clearing (the loading icon / title change).
  - Runs only while a step waits.
- **Effort:** S–M. **Cost:** about 1–2% CPU only during waits **[inf]**.

#### 15. Text record of each screen per step

- **What the user gets:** "what was on the last page", "read me what it said before I clicked", and better follow-up decisions. This is a cheap text stand-in for Skydive's video history.
- **How:** keep the compact UIA text snapshot taken at each step, about 2 KB each, last 10 entries, in memory only, cleared with the session timeline. The read and describe actions can read it.
- **Effort:** XS–S. **Cost:** about 20 KB of RAM.

### Deliberately not recommended

- **Always listening without push-to-talk.** Skydive does this, but OpenAI bills background listening and gives no published false-trigger behaviour. **[doc]** On our hardware it would keep the mic, VAD and possibly Whisper running all the time.
  - A cheaper middle ground **[inf]**: after a command finishes, keep a 6 s "follow-up window" in which voice-activity detection can start a recording without the hotkey. This makes "…and then the next one" natural. Make it optional.
- **Feeding screenshots to the vision model on every step.** This is too slow on 4 GB (today it means a server restart). Keep vision for `describe` and as the last fallback when UIA returns no named controls (games, canvas apps). Windows OCR with word boxes is the cheaper second fallback for clicking visible text.
- **Larger models.** Accuracy comes first from #6–#9 (structure, verification and constraints), not from a bigger LLM that would not fit beside Whisper.

### Suggested order

#0 → #1 → #3 → #8 → #13 → #6 → #7 → #5 → #12 → #4 → #11 → #2 → #9 → #10 → #14 → #15.

The cheap speed and accuracy wins come first. #6 and #7 then fix the "open browser and go to a site" failure from start to finish. The time features build on the event hooks from #13.

---

## Sources

- OpenAI, Meet Skydive: https://openai.com/index/meet-skydive/
- OpenAI Help Center, Using Skydive on your Mac: https://help.openai.com/en/articles/20001745-using-skydive-on-your-mac
- OpenAI system-card addendum, Skydive: https://deploymentsafety.openai.com/gpt-6-1-terra/skydive
- OpenAI, Safeguards for Skydive: https://deploymentsafety.openai.com/gpt-6-1-terra/safeguards-for-skydive
- OpenAI, Computer-Using Agent: https://openai.com/index/computer-using-agent/
- OpenAI API, Computer use guide: https://developers.openai.com/api/docs/guides/tools-computer-use
- OpenAI API, Realtime VAD guide: https://developers.openai.com/api/docs/guides/realtime-vad
- OpenAI, Acquisition of Software Applications Inc.: https://openai.com/index/openai-acquires-software-applications-incorporated/
- MacStories, Skydive: https://www.macstories.net/stories/openais-skydive-redefines-computer-use-again/
- MacStories, Sky preview: https://www.macstories.net/stories/sky-for-mac-preview/
- VentureBeat: https://venturebeat.com/orchestration/openai-unveils-skydive-a-persistent-audio-visual-agent-that-controls-your-entire-computer-by-voice-in-near-realtime
- MacDailyNews: https://macdailynews.com/2026/12/14/openai-launches-skydive-a-new-voice-powered-way-to-control-your-mac-with-chatgpt/amp/
- Latent Space: https://latent.space/p/ainews-template-substack-style-6ccd999f58f86e89/
- vanja.io: https://vanja.io/chatgpt-skydive/
- agentspulse: https://agentspulse.github.io/tutorials/openai-skydive/
- dev.to (axrisi): https://dev.to/axrisi/openai-skydive-on-macos-26x-speed-27hwk-quotas-and-terra-red-team-numbers-5fj4
