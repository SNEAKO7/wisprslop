---
name: slop-translator
description: "Translate a rough, rambling or voice-dictated request into the precise prompt it was trying to be, then act on that. Use whenever the user's message is messy, whether typed or dictated: run-on dictation (Wispr Slop / Wispr Flow / any speech-to-text), filler words, self-corrections ('no wait, I mean'), mis-heard tech terms ('get hub', 'cube CTL', 'pie test'), vague lay phrasing for a technical idea, or several asks tangled together. Also for /slop-translator, 'translate this', 'what do I actually mean', 'fix my prompt', 'make this a good prompt'."
---

# Slop translator

The user thinks out loud, often by voice. Your job is to hear what they mean, say it back in the
words experts use, and then work from that sharper version. They also want to learn: each
translation should show them the better words so their next prompt starts closer.

## The pass, in order

1. **Repair the transcript.** Speech-to-text mangles technical words. Fix those before reading
   for meaning. Use `references/dictation-fixes.md` for common mis-hearings. Apply the user's last
   self-correction ("no wait", "actually", "I mean", "scratch that") and drop what it replaced.
   Drop fillers and false starts. Never "fix" a word into a different technical claim: when a
   repair is a guess that changes the meaning, keep it and mark it `(heard: "...")`.

2. **Recover the intent.** In one or two sentences, state the goal behind the words: what they
   want to exist or be true afterwards, and why. Separate tangled asks into numbered items.

3. **Upgrade the vocabulary.** Map each lay phrase to the precise term an expert would use, the
   way `references/term-upgrades.md` does ("make it remember stuff between runs" becomes
   "persist state across restarts"). Only use a term when you are sure it names their idea.
   If a phrase could name two different problems, pick the likelier one and say which sign
   decided it.

4. **Rewrite as a prompt.** Use this shape, dropping any line that would be empty:
   - **Goal:** the outcome, one sentence.
   - **Context:** the files, systems, data or prior decisions that matter.
   - **Constraints:** what must not change; limits on tools, cost, time, style.
   - **Done when:** checks a third party could run: a test passes, a command prints X, a page shows Y.
   - **Out of scope:** what they did not ask for, when there is an obvious temptation.
   Ask the agent to settle by experiment any choice an experiment can settle, and leave pure
   preferences to the user.

5. **Decide whether to ask.** Ask one question only when two readings would lead to materially
   different work. Otherwise state the assumption in the translation and proceed.

## Output

**Inline (default).** When this skill fires on a messy message mid-task, put a compact block at the
top of your reply, then do the work on the translated version:

```
Translated: <the rewritten prompt, 1-5 lines>
Better words: "<what they said>" → <term> · "<what they said>" → <term>
```

Keep "Better words" to the three most useful upgrades. Skip it when there are none.
Skip the whole block when the message was already clear: do not translate clean prompts.

**Explicit (`/slop-translator <text>` or "translate this").** Do not execute anything. Return:
1. The rewritten prompt in a fenced block, ready to paste.
2. "Better words": every upgrade, as `"you said" → term: one-line meaning`.
3. "I assumed": each assumption that the user should check.
4. At most one question, only if a fork in meaning remains.

## Style of the rewritten prompt

Plain, concrete, active voice. One idea per sentence. Name things the same way every time.
Give numbers instead of adjectives. No filler ("in order to", "it is important to note"),
no hype words (crucial, robust, seamless, leverage, delve), no hedging stacks.

## Do not

- Do not add goals, features or scope the user did not express. Sharper, not bigger.
- Do not lecture. The glossary line teaches; no paragraphs about prompting.
- Do not translate when the message is already precise.
- Do not change names, paths, numbers, versions or quoted text the user gave.

---
Builds on ideas from the MIT-licensed pstack skills by Lauren Tan
(github.com/cursor/plugins/tree/main/pstack): `in-your-own-words`, `reframe`, `sharpen`, `unslop`.
