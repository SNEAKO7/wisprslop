"""UserPromptSubmit hook: slop-translator on the local model, so it costs no Claude tokens.

Each prompt of six or more words goes to Wispr Slop's local model (`wback translate`), and the result
("Translated: ..." and "Better words: ...") is shown to you as a hook message. Nothing is added to
Claude's context and Claude is not asked to translate.

Switch (in ~/.claude/settings.json):  "skillOverrides": { "slop-translator": "user-invocable-only" }  -> translate
                                      locally; the skill stays usable as /slop-translator but Claude never loads it itself
                                      "skillOverrides": { "slop-translator": "off" }  -> hook off, skill hidden
Prints nothing when off, for slash commands, for very short prompts, or when Wispr Slop or its model is not ready.
"""
import json, os, subprocess, sys

WBACK = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Programs", "WisprSlop", "wback.exe")

def switch_on():
    try:
        with open(os.path.join(os.path.expanduser("~"), ".claude", "settings.json"), encoding="utf-8") as f:
            value = (json.load(f).get("skillOverrides") or {}).get("slop-translator", "on")
    except (OSError, ValueError):
        return False  # unreadable settings: stay quiet rather than guess
    return value != "off"

def main():
    try:
        prompt = (json.load(sys.stdin).get("prompt") or "").strip()
    except ValueError:
        return
    if not switch_on() or not prompt or prompt[0] in "/!" or len(prompt.split()) < 6 or not os.path.isfile(WBACK):
        return
    try:
        done = subprocess.run([WBACK, "translate", "-"], input=prompt.encode("utf-8"), capture_output=True,
                              timeout=8, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    except (OSError, subprocess.TimeoutExpired):
        return
    text = done.stdout.decode("utf-8", "replace").strip()
    if done.returncode == 0 and text.startswith("Translated:"):
        print(json.dumps({"systemMessage": text}))  # ASCII-escaped: safe whatever the console code page

main()
