using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UIElements;

namespace Batta.Claude
{
    public class ClaudeWindow : EditorWindow, IHasCustomMenu
    {
        enum Kind { User, Claude, Tool, Error }

        [Serializable]
        class Entry
        {
            public Kind kind;
            public string text;
        }

        const string RunKey = "ClaudeForUnity.Run";
        const string OffsetKey = "ClaudeForUnity.Offset";
        static readonly List<string> Modes = new() { "Ask", "Edit files", "Edit + control Unity" };
        static readonly List<string> Models = new() { "Default model", "opus", "sonnet", "haiku" };

        [SerializeField] List<Entry> entries = new();
        [SerializeField] string session = "";
        [SerializeField] string draft = "";
        [SerializeField] int mode = 1;
        [SerializeField] int model;
        [SerializeField] bool sendSelection = true;
        [SerializeField] bool sendConsole = true;
        [SerializeField] string sentConsole = "";
        [SerializeField] bool changedFiles;

        Task<AuthResult> authTask;
        bool sendAfterAuth;
        AuthResult auth;
        double nextAliveCheck;

        VisualElement banner;
        Label bannerText, status;
        Button signIn, sendButton;
        ScrollView log;
        TextField input;

        // SessionState survives domain reloads but not an Editor restart, so an old process id is never reused.
        static string RunFolder
        {
            get => SessionState.GetString(RunKey, "");
            set => SessionState.SetString(RunKey, value);
        }

        static bool Running => RunFolder.Length > 0;

        [MenuItem("Window/Claude")]
        static void Open() => GetWindow<ClaudeWindow>("Claude").minSize = new Vector2(320, 300);

        public void AddItemsToMenu(GenericMenu menu)
        {
            menu.AddItem(new GUIContent("Set Claude CLI path..."), false, () =>
            {
                var path = EditorUtility.OpenFilePanel("Claude CLI", "", "");
                if (path.Length == 0) return;
                EditorPrefs.SetString(ClaudeCli.PathPref, path);
                CheckAuth();
            });
            menu.AddItem(new GUIContent("Find Claude CLI automatically"), false, () =>
            {
                EditorPrefs.DeleteKey(ClaudeCli.PathPref);
                CheckAuth();
            });
        }

        void OnEnable()
        {
            EditorApplication.update += Poll;
            EditorApplication.quitting += StopRun;
        }

        void OnDisable()
        {
            EditorApplication.update -= Poll;
            EditorApplication.quitting -= StopRun;
        }

        void OnDestroy()
        {
            StopRun();
            RunFolder = "";
        }

        void CreateGUI()
        {
            var root = rootVisualElement;
            root.style.paddingLeft = root.style.paddingRight = root.style.paddingTop = root.style.paddingBottom = 6;

            var bar = Row();
            var modeField = new DropdownField(Modes, mode)
            {
                tooltip = "Ask: read only.\nEdit files: changes project files without asking first.\n" +
                          "Edit + control Unity: also runs commands and C# code in this Editor."
            };
            modeField.RegisterValueChangedCallback(_ => mode = modeField.index);
            var modelField = new DropdownField(Models, model);
            modelField.RegisterValueChangedCallback(_ => model = modelField.index);
            var spacer = new VisualElement { style = { flexGrow = 1 } };
            bar.Add(modeField);
            bar.Add(modelField);
            bar.Add(spacer);
            bar.Add(new Button(NewChat) { text = "New chat" });
            root.Add(bar);

            banner = new VisualElement
            {
                style =
                {
                    backgroundColor = new Color(0.85f, 0.55f, 0.1f, 0.25f), marginTop = 6,
                    paddingLeft = 8, paddingRight = 8, paddingTop = 6, paddingBottom = 6
                }
            };
            bannerText = new Label { style = { whiteSpace = WhiteSpace.Normal } };
            var bannerButtons = Row();
            signIn = new Button(SignIn) { text = "Sign in" };
            bannerButtons.Add(signIn);
            bannerButtons.Add(new Button(CheckAuth) { text = "Check again" });
            banner.Add(bannerText);
            banner.Add(bannerButtons);
            root.Add(banner);

            log = new ScrollView { style = { flexGrow = 1, marginTop = 6, marginBottom = 6 } };
            root.Add(log);

            input = new TextField { multiline = true, value = draft };
            input.textEdition.placeholder = "Ask Claude about this project (Shift+Enter for a new line)";
            input.style.minHeight = 54;
            input.style.maxHeight = 160;
            input.style.whiteSpace = WhiteSpace.Normal;
            input.RegisterValueChangedCallback(e => draft = e.newValue);
            input.RegisterCallback<KeyDownEvent>(e =>
            {
                var enter = e.keyCode is KeyCode.Return or KeyCode.KeypadEnter || e.character is '\n' or '\r';
                if (!enter || e.shiftKey) return;
                e.StopImmediatePropagation();
                input.focusController.IgnoreEvent(e);
                if (e.keyCode is KeyCode.Return or KeyCode.KeypadEnter) Send();
            }, TrickleDown.TrickleDown);
            root.Add(input);

            var bottom = Row();
            var selection = new Toggle { text = "Selection", value = sendSelection };
            selection.tooltip = "Tell Claude the open scene and what is selected in the Editor.";
            selection.RegisterValueChangedCallback(e => sendSelection = e.newValue);
            var consoleToggle = new Toggle { text = "Console", value = sendConsole };
            consoleToggle.tooltip = "Send Claude the errors and warnings in the Console, including compile errors.";
            consoleToggle.RegisterValueChangedCallback(e => sendConsole = e.newValue);
            status = new Label { style = { flexGrow = 1, unityTextAlign = TextAnchor.MiddleRight, opacity = 0.7f } };
            sendButton = new Button(() => { if (Running) StopRun(); else Send(); });
            bottom.Add(selection);
            bottom.Add(consoleToggle);
            bottom.Add(status);
            bottom.Add(sendButton);
            root.Add(bottom);

            RefreshLog();
            RefreshState();
            CheckAuth();
        }

        static VisualElement Row() =>
            new() { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center, flexShrink = 0 } };

        void NewChat()
        {
            StopRun();
            RunFolder = "";
            entries.Clear();
            session = "";
            sentConsole = "";
            RefreshLog();
            RefreshState();
        }

        void CheckAuth()
        {
            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                auth = new AuthResult { Message = "This window supports macOS and Linux only." };
                RefreshState();
                return;
            }
            var cli = ClaudeCli.FindExecutable();
            if (cli == null)
            {
                auth = new AuthResult
                {
                    Message = "Claude Code was not found. Install it from claude.com/claude-code, " +
                              "or set its path from this window's menu."
                };
                sendAfterAuth = false;
                RefreshState();
                return;
            }
            authTask = ClaudeCli.CheckAuth(cli);
            RefreshState();
        }

        void SignIn()
        {
            var cli = ClaudeCli.FindExecutable();
            if (cli == null) return;
            var command = ClaudeCli.SignInCommand(cli);
            if (Application.platform != RuntimePlatform.OSXEditor)
            {
                EditorGUIUtility.systemCopyBuffer = command;
                bannerText.text = "The sign-in command is on your clipboard. Run it in a terminal, then press Check again.";
                return;
            }
            var folder = Path.Combine(ClaudeCli.ProjectRoot, "Library/ClaudeForUnity");
            Directory.CreateDirectory(folder);
            var script = Path.Combine(folder, "sign-in.command");
            File.WriteAllText(script, "#!/bin/sh\n" + command + "\n");
            using (var chmod = Process.Start("/bin/chmod", "+x \"" + script + "\"")) chmod.WaitForExit();
            using (Process.Start("/usr/bin/open", "\"" + script + "\"")) { }
            bannerText.text = "Finish signing in through Terminal and your browser, then press Check again.";
        }

        void Send()
        {
            if (Running || authTask != null || string.IsNullOrWhiteSpace(draft)) return;
            // Checked before every message, because the login can change outside Unity.
            sendAfterAuth = true;
            CheckAuth();
        }

        void StartRun()
        {
            var text = draft.Trim();
            if (text.Length == 0) return;
            var folder = Path.Combine(ClaudeCli.ProjectRoot, "Library/ClaudeForUnity", Guid.NewGuid().ToString("N"));
            var prompt = sendSelection ? text + EditorContext() : text;
            var console = sendConsole ? ConsoleReader.Read() : null;
            // Repeating an unchanged Console would only use up the plan's limits.
            if (console != null)
                prompt += "\n\n<unity-console>\n" +
                          (console == sentConsole ? "Unchanged since the last message that included it." : console) +
                          "\n</unity-console>";
            try
            {
                ClaudeCli.StartRun(ClaudeCli.FindExecutable(), folder, prompt,
                    (ClaudeMode)mode, model == 0 ? "" : Models[model], session);
            }
            catch (Exception e)
            {
                Add(Kind.Error, "Could not start Claude: " + e.Message);
                return;
            }
            if (console != null) sentConsole = console;
            RunFolder = folder;
            SessionState.SetInt(OffsetKey, 0);
            nextAliveCheck = EditorApplication.timeSinceStartup + 5;
            changedFiles = false;
            Add(Kind.User, text);
            input.value = draft = "";
            RefreshState();
        }

        static string EditorContext()
        {
            var text = new StringBuilder("\n\n<unity-editor-context>\n");
            var scene = EditorSceneManager.GetActiveScene();
            text.AppendLine($"Open scene: {(scene.path.Length > 0 ? scene.path : "untitled")}{(scene.isDirty ? " (unsaved changes)" : "")}");
            foreach (var item in Selection.objects.Take(20))
            {
                var path = AssetDatabase.GetAssetPath(item);
                if (path.Length > 0)
                {
                    text.AppendLine("Selected asset: " + path);
                }
                else if (item is GameObject go)
                {
                    var name = go.name;
                    for (var parent = go.transform.parent; parent != null; parent = parent.parent) name = parent.name + "/" + name;
                    var components = go.GetComponents<Component>().Where(c => c != null).Select(c => c.GetType().Name);
                    text.AppendLine($"Selected object: {name} [{string.Join(", ", components)}]");
                }
            }
            return text.Append("</unity-editor-context>").ToString();
        }

        static void StopRun()
        {
            if (Running) ClaudeCli.Stop(RunFolder);
        }

        void Poll()
        {
            if (log == null) return;
            if (authTask is { IsCompleted: true })
            {
                auth = authTask.IsFaulted
                    ? new AuthResult { Message = "Could not read the Claude login status." }
                    : authTask.Result;
                authTask = null;
                var send = sendAfterAuth && auth.Ok;
                sendAfterAuth = false;
                if (send) StartRun();
                RefreshState();
            }
            if (!Running) return;

            // Look for the exit file first, so output written just before it is still read.
            var folder = RunFolder;
            var exitFile = Path.Combine(folder, "exit");
            var exited = File.Exists(exitFile);
            ReadOutput(Path.Combine(folder, "out.jsonl"));
            if (exited)
            {
                Finish(folder, File.ReadAllText(exitFile).Trim());
            }
            else if (EditorApplication.timeSinceStartup > nextAliveCheck)
            {
                nextAliveCheck = EditorApplication.timeSinceStartup + 5;
                if (!IsAlive(folder) && !File.Exists(exitFile)) Finish(folder, "lost");
            }
        }

        static bool IsAlive(string folder)
        {
            try
            {
                using var process = Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(folder, "pid"))));
                return !process.HasExited;
            }
            catch (Exception)
            {
                return false;
            }
        }

        void ReadOutput(string file)
        {
            if (!File.Exists(file)) return;
            var offset = SessionState.GetInt(OffsetKey, 0);
            byte[] bytes;
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (stream.Length <= offset) return;
                stream.Position = offset;
                bytes = new byte[stream.Length - offset];
                var read = 0;
                while (read < bytes.Length)
                {
                    var count = stream.Read(bytes, read, bytes.Length - read);
                    if (count == 0) break;
                    read += count;
                }
            }
            var end = Array.LastIndexOf(bytes, (byte)'\n') + 1;
            if (end == 0) return;
            SessionState.SetInt(OffsetKey, offset + end);
            foreach (var line in Encoding.UTF8.GetString(bytes, 0, end).Split('\n'))
            {
                if (line.Length == 0) continue;
                try { Handle(JObject.Parse(line)); }
                catch (JsonException) { }
            }
            RefreshLog();
        }

        void Handle(JObject message)
        {
            switch ((string)message["type"])
            {
                case "system" when (string)message["subtype"] == "init":
                    session = (string)message["session_id"] ?? session;
                    break;
                case "stream_event":
                    var streamed = message["event"];
                    if ((string)streamed?["type"] == "content_block_start" &&
                        (string)streamed["content_block"]?["type"] == "text")
                        entries.Add(new Entry { kind = Kind.Claude, text = "" });
                    else if ((string)streamed?["delta"]?["type"] == "text_delta" && entries.Count > 0)
                        entries[^1].text += (string)streamed["delta"]["text"];
                    break;
                case "assistant":
                    foreach (var block in Blocks(message, "tool_use"))
                    {
                        var tool = (string)block["name"];
                        if (tool is "Edit" or "Write" or "Bash") changedFiles = true;
                        var args = block["input"];
                        var detail = (string)(args?["file_path"] ?? args?["command"] ?? args?["pattern"]) ?? "";
                        entries.Add(new Entry
                        {
                            kind = Kind.Tool, text = tool + "  " + detail.Replace(ClaudeCli.ProjectRoot + "/", "")
                        });
                    }
                    break;
                case "user":
                    foreach (var block in Blocks(message, "tool_result"))
                        if ((bool?)block["is_error"] ?? false)
                            entries.Add(new Entry { kind = Kind.Tool, text = "Failed: " + Short(block["content"]) });
                    break;
                case "result" when (bool?)message["is_error"] ?? false:
                    entries.Add(new Entry
                    {
                        kind = Kind.Error,
                        text = (string)message["result"] ?? message["errors"]?.ToString() ?? "Claude stopped with an error."
                    });
                    break;
            }
        }

        static IEnumerable<JToken> Blocks(JObject message, string type) =>
            message["message"]?["content"] is JArray content
                ? content.Where(b => b is JObject && (string)b["type"] == type)
                : Enumerable.Empty<JToken>();

        static string Short(JToken content)
        {
            var text = content is JArray parts
                ? string.Join(" ", parts.Select(p => (string)p["text"]))
                : content?.ToString() ?? "";
            return text.Length > 300 ? text.Substring(0, 300) + "..." : text;
        }

        void Finish(string folder, string exitCode)
        {
            RunFolder = "";
            if (exitCode is "143" or "130" or "137")
            {
                Add(Kind.Tool, "Stopped");
            }
            else if (exitCode != "0" && (entries.Count == 0 || entries[^1].kind != Kind.Error))
            {
                var errorFile = Path.Combine(folder, "err.txt");
                var error = File.Exists(errorFile) ? File.ReadAllText(errorFile).Trim() : "";
                Add(Kind.Error, error.Length > 0 ? error : $"Claude ended unexpectedly ({exitCode}).");
            }
            try { Directory.Delete(folder, true); }
            catch (IOException) { }
            RefreshState();
            // In Play mode, leave importing to Unity so a script change does not interrupt the game.
            if (changedFiles && !EditorApplication.isPlaying) AssetDatabase.Refresh();
        }

        void Add(Kind kind, string text)
        {
            entries.Add(new Entry { kind = kind, text = text });
            RefreshLog();
        }

        void RefreshLog()
        {
            if (log == null) return;
            var atEnd = log.verticalScroller.value >= log.verticalScroller.highValue - 20;
            if (log.childCount > entries.Count) log.Clear();
            var firstChanged = Mathf.Max(0, log.childCount - 1);
            while (log.childCount < entries.Count) log.Add(Bubble(entries[log.childCount].kind));
            for (var i = firstChanged; i < entries.Count; i++)
                if (log[i] is Label label && label.text != entries[i].text) label.text = entries[i].text;
            if (atEnd) log.schedule.Execute(() => log.verticalScroller.value = log.verticalScroller.highValue).ExecuteLater(30);
        }

        static Label Bubble(Kind kind)
        {
            var label = new Label { enableRichText = false };
            label.selection.isSelectable = true;
            var style = label.style;
            style.whiteSpace = WhiteSpace.PreWrap;
            style.marginBottom = 4;
            style.paddingLeft = style.paddingRight = 8;
            style.paddingTop = style.paddingBottom = kind == Kind.Tool ? 1 : 5;
            if (kind == Kind.User) style.backgroundColor = new Color(0.5f, 0.5f, 0.5f, 0.2f);
            if (kind == Kind.Error) style.backgroundColor = new Color(0.8f, 0.2f, 0.2f, 0.25f);
            if (kind == Kind.Tool)
            {
                style.fontSize = 11;
                style.opacity = 0.65f;
            }
            return label;
        }

        void RefreshState()
        {
            if (status == null) return;
            var checking = authTask != null;
            banner.style.display = auth.Ok || auth.Message == null ? DisplayStyle.None : DisplayStyle.Flex;
            bannerText.text = auth.Message;
            signIn.SetEnabled(ClaudeCli.FindExecutable() != null);
            sendButton.text = Running ? "Stop" : "Send";
            sendButton.SetEnabled(Running || !checking);
            status.text = Running ? "Working..." : checking ? "Checking login..." : auth.Ok ? auth.Message : "";
        }
    }
}
