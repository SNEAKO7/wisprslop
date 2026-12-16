"""UserPromptSubmit hook: slop-translator on the local model, so it costs no Claude tokens.

Each prompt of 6 to 400 words goes to Wispr Slop's local model (`wback translate`), which states its intent and
rewrites it as a senior developer would; the result ("Intent", "Translated", "Done when", "Better words") is
shown to you as a hook message. Nothing is added to Claude's context and Claude is not asked to translate.

On/off: "Slop translator (local AI, no Claude tokens)" at the top of Wispr Slop's menu (right-click the pill or the
tray icon), or TranslatePrompts in ~/.wispr-back/settings.json.
The Claude skill of the same name is separate and can stay off ("skillOverrides": { "slop-translator": "off" }).
Prints nothing when switched off, for slash commands, for very short or very long prompts (pasted logs, code), or
when Wispr Slop or its model is not ready.
"""
import json, os, subprocess, sys

WBACK = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Programs", "WisprSlop", "wback.exe")

def main():
    try:
        prompt = (json.load(sys.stdin).get("prompt") or "").strip()
    except ValueError:
        return
    if not prompt or prompt[0] in "/!" or not 6 <= len(prompt.split()) <= 400 or not os.path.isfile(WBACK):
        return
    try:
        done = subprocess.run([WBACK, "translate", "-"], input=prompt.encode("utf-8"), capture_output=True,
                              timeout=9, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    except (OSError, subprocess.TimeoutExpired):
        return
    text = done.stdout.decode("utf-8", "replace").strip()
    if done.returncode == 0 and text.startswith(("Intent:", "Translated:")):
        print(json.dumps({"systemMessage": text}))  # ASCII-escaped: safe whatever the console code page

main()
