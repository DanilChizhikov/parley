using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DTech.Parley.Editor.Mcp;
using DTech.Parley.Editor.Skills;
using DTech.Parley.Editor.Tools;
using DTech.Parley.Editor.Tools.Builtin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Parley.Core;
using Parley.Core.Skills;

namespace DTech.Parley.Editor.Agents
{
    internal sealed class CoreToolRuntime : IToolProvider, IBoundedToolExecutor
    {
        private readonly ToolCatalog _catalog;
        private readonly CoreSessionHost _host;
        private readonly Action<PermissionMode> _setMode;
        private readonly CoreMcpRuntime _mcp;
        private readonly Dictionary<string, ToolDefinition> _definitions = new (StringComparer.Ordinal);
        private readonly HashSet<string> _readFiles = new (StringComparer.OrdinalIgnoreCase);
        private readonly string _root;
        private SkillCatalog _skills;
        private SkillConfiguration _skillConfiguration = new ();

        public CoreToolRuntime(ToolCatalog catalog, CoreSessionHost host, Action<PermissionMode> setMode)
        {
            _catalog = catalog;
            _host = host;
            _setMode = setMode;
            CoreFileSystem fileSystem = new ();
            _root = fileSystem.NormalizeSystemAliases(ProjectPaths.Root);
            _mcp = new CoreMcpRuntime(_root, host);
            for (int i = 0; i < _catalog.Tools.Count; i++)
            {
                IParleyTool tool = _catalog.Tools[i];
                ToolDefinition definition = Describe(tool);
                _definitions.Add(definition.Name, definition);
            }

            ToolDefinition skill = new ("Skill", "Load an enabled skill by name.",
                "{\"type\":\"object\",\"properties\":{\"skill\":{\"type\":\"string\"},\"args\":{\"type\":\"string\"}},\"required\":[\"skill\"]}")
            {
                Effect = ToolEffect.Read
            };
            _definitions.Add(skill.Name, skill);
        }

        public IReadOnlyList<ToolDefinition> Tools => _definitions.Values.Concat(_mcp.Tools).ToArray();
        public ToolCatalog Catalog => _catalog;
        public IReadOnlyList<McpServerStatus> McpStatuses => _mcp.Statuses;
        public string CorrelationId { get; set; }

        public void SetMcpConfiguration(McpConfiguration configuration) => _mcp.SetConfiguration(configuration);

        public Task RefreshMcpAsync(PermissionMode mode, CancellationToken token) => _mcp.RefreshAsync(mode, token);

        public async Task RefreshSkillsAsync(SkillConfiguration configuration, CancellationToken token)
        {
            string folder = configuration.LibraryFolder ?? SkillLibrary.Folder;
            SkillCatalogPaths paths = new (_root, folder);
            SkillCatalogLoader loader = new (new CoreSkillFiles());
            _skills = await loader.LoadAsync(paths, token);
            _skillConfiguration = configuration;
        }

        public ToolRegistry CreateRegistry() => new (this);

        public SessionCapabilitySnapshot AddSkillCapabilities(SessionCapabilitySnapshot snapshot) =>
            _skills?.AddCapabilities(snapshot) ?? snapshot;

        public IReadOnlyList<SkillInfo> ReadSkills(SkillConfiguration configuration)
        {
            if (_skills == null)
            {
                return Array.Empty<SkillInfo>();
            }

            return _skills.Skills.Select(skill => new SkillInfo
            {
                Name = skill.Name,
                Description = skill.Description,
                ArgumentHint = skill.ArgumentHint,
                IsLibrary = configuration.LibraryNames.Contains(skill.Name)
            }).ToArray();
        }

        public string RenderSkill(SkillInvocation invocation)
        {
            if (_skills == null || !_skillConfiguration.IsEnabled(invocation.Name) ||
                !_skills.Skills.Any(skill => skill.Name == invocation.Name))
            {
                return null;
            }

            global::Parley.Core.Skills.SkillInvocation selected = new (invocation.Name, invocation.Arguments ?? string.Empty);
            return _skills.PreparePrompt(string.Empty, selected);
        }

        public bool ValidateArguments(ToolCall call) =>
            _definitions.ContainsKey(call.Name) || _mcp.ValidateArguments(call);

        public async ValueTask<ToolCompleted> ExecuteAsync(BoundedToolInvocation invocation, CancellationToken cancellationToken)
        {
            ToolCall call = invocation.Call;
            if (!_definitions.TryGetValue(call.Name, out ToolDefinition definition))
            {
                return await _mcp.ExecuteAsync(invocation, cancellationToken);
            }

            JObject input = JObject.Parse(call.ArgumentsJson);
            if (call.Name == "Skill")
            {
                string skillName = (string)input["skill"];
                SkillInvocation requested = new () { Name = skillName, Arguments = (string)input["args"] ?? string.Empty };
                string content = RenderSkill(requested);
                return new ToolCompleted(call.Id, content ?? "Skill unavailable.", content == null);
            }

            if (!_catalog.TryGet(call.Name, out IParleyTool tool))
            {
                return new ToolCompleted(call.Id, "Unknown tool.", true);
            }

            foreach (var path in invocation.Paths)
            {
                if (path.Value.Count == 1)
                {
                    input[path.Key] = path.Value[0];
                }
            }

            string correlation = CorrelationId;
            Task<ToolResult> execution = null;
            await MainThread.InvokeAsync(() =>
            {
                ToolContext context = new ()
                {
                    ProjectRoot = _root,
                    ToolUseId = call.Id,
                    TurnCorrelationId = correlation,
                    AskUser = definition.Effect == ToolEffect.UserInput
                        ? (_, _) => Task.FromResult(new Decision { Allow = true, UpdatedInput = input, Message = invocation.ApprovalMessage })
                        : _host.AskAsync,
                    GetMode = () => invocation.Mode == global::Parley.Core.PermissionMode.Plan ? PermissionMode.Plan : PermissionMode.Default,
                    SetMode = _setMode
                };
                context.ReadFiles.UnionWith(_readFiles);
                execution = ExecuteOnMainAsync(tool, (input, context), cancellationToken);
            }, cancellationToken);
            ToolResult result = await execution;
            string body = result.Structured?.ToString(Formatting.None) ?? result.Text;
            return new ToolCompleted(call.Id, body, result.IsError);
        }

        public ValueTask DisposeAsync() => _mcp.DisposeAsync();

        private async Task<ToolResult> ExecuteOnMainAsync(IParleyTool tool, (JObject Input, ToolContext Context) settings,
            CancellationToken cancellationToken)
        {
            ToolResult result = await tool.ExecuteAsync(settings.Input, settings.Context, cancellationToken);
            _readFiles.UnionWith(settings.Context.ReadFiles);
            return result;
        }

        private static ToolDefinition Describe(IParleyTool tool)
        {
            string name = tool.Name;
            bool unity = name.StartsWith(ToolCatalog.UnityLocalPrefix, StringComparison.Ordinal) ||
                tool.GetType().Namespace?.Contains(".Tools.UnityTools") == true;
            ToolEffect effect = tool.Kind switch
            {
                ToolKind.ReadOnly when name != "delegate_to_agent" => ToolEffect.Read,
                ToolKind.FileEdit => ToolEffect.Edit,
                ToolKind.Execute => ToolEffect.Process,
                ToolKind.Interactive when name != "TodoWrite" => ToolEffect.UserInput,
                _ => ToolEffect.Opaque
            };
            string[] paths = name switch
            {
                "Read" or "Write" or "Edit" => new[] { "file_path" },
                "Glob" or "Grep" => new[] { "path" },
                _ => Array.Empty<string>()
            };
            JObject schema = (JObject)tool.InputSchema.DeepClone();
            for (int i = 0; i < paths.Length; i++)
            {
                if (schema["properties"]?[paths[i]] is JObject field)
                {
                    field["description"] = "Path relative to the project root.";
                }
            }

            return new ToolDefinition(name, tool.Description, schema.ToString(Formatting.None))
            {
                Effect = effect,
                RequiresUnityGrant = unity,
                PathArguments = paths
            };
        }
    }
}
