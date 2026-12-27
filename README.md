# Claude for Unity

Chat with Claude inside the Unity Editor. Needs Unity 6 or newer on macOS or Linux, and Claude Code installed.

## Install

In **Window > Package Manager**, press **+**, choose the option to install from a git URL, and enter:

```
https://github.com/MaipaEngine/claude-for-unity.git
```

**Edit + control Unity** mode also needs Unity's Pipeline package (`com.unity.pipeline`) and its `unity` CLI.

## Use

Open **Window > Claude**.

Runs the [Claude Code CLI](https://claude.com/claude-code) with the account it is signed in to.
The window refuses to send while the CLI is signed in with an API key, so it never bills API credits.
To use your subscription, press **Sign in** or run `claude auth login --claudeai`.

| Mode | Claude can |
| --- | --- |
| Ask | Read and search project files |
| Edit files | Also create and change files, without asking first |
| Edit + control Unity | Also run `unity command ...` in the open Editor, which includes running C# code |

There is no per-action approval prompt: Claude Code denies whatever the mode does not allow.
In the last mode it also lets through harmless read-only shell commands and any your own Claude Code settings allow.

With **Console** ticked, each message includes the Console's newest errors and warnings, compile errors included.
With **Selection** ticked, it includes the open scene and the selected objects.

Commit before large changes so you can undo them.

Run files are kept in `Library/ClaudeForUnity`. To use a CLI in an unusual place, set it from the window's menu.
