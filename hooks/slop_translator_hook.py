"""UserPromptSubmit hook: when slop-translator is switched on, ask Claude to translate each prompt first.

Switch (in ~/.claude/settings.json):  "skillOverrides": { "slop-translator": "on" }   -> translate every prompt
                                      "skillOverrides": { "slop-translator": "off" }  -> skill and hook both off
Prints nothing (no effect) when off, for slash commands, and for very short prompts.
"""
import json, os, sys

def switch_on():
    try:
        with open(os.path.join(os.path.expanduser("~"), ".claude", "settings.json"), encoding="utf-8") as f:
            value = (json.load(f).get("skillOverrides") or {}).get("slop-translator", "on")
    except (OSError, ValueError):
        return False  # unreadable settings: stay quiet rather than guess
    return value not in ("off", "user-invocable-only")

def main():
    try:
        prompt = (json.load(sys.stdin).get("prompt") or "").strip()
    except ValueError:
        return
    if not switch_on() or not prompt or prompt[0] in "/!" or len(prompt.split()) < 6:
        return
    print(json.dumps({"hookSpecificOutput": {
        "hookEventName": "UserPromptSubmit",
        "additionalContext": (
            "slop-translator is switched on. Before acting on this prompt, load the slop-translator skill "
            "and apply it: open your reply with its short 'Translated:' and 'Better words:' lines, then work "
            "from the translated version. If the prompt is already precise, skip the translation without comment."
        ),
    }}))

main()
