using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DTech.Parley.Editor.Agents.Claude;
using DTech.Parley.Editor.Agents.Codex;
using DTech.Parley.Editor.Secrets;
using Parley.Core;
using Parley.Core.Claude;
using Parley.Core.Codex;
using Parley.Core.OpenAi;
using PortableBackend = Parley.Core.IAgentBackend;

namespace DTech.Parley.Editor.Agents
{
    internal sealed class CoreBackendFactory
    {
        private static readonly HttpClient Http = new () { Timeout = Timeout.InfiniteTimeSpan };
        private readonly ParleyProfile _profile;
        private readonly CoreSecretStore _secrets;
        private readonly CoreProcessRunner _processes = new ();

        public CoreBackendFactory(ParleyProfile profile, CoreSecretStore secrets)
        {
            _profile = profile;
            _secrets = secrets;
        }

        public async Task<PortableBackend> CreateAsync((string Model, string Effort, string Instructions) selection,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (_profile.Kind)
            {
                case ProfileKind.ClaudeCode:
                    string claude = await ClaudeCliLocator.LocateAsync(ParleyUserSettings.instance.CliPathOverride);
                    if (string.IsNullOrEmpty(claude))
                    {
                        throw new AgentBackendException("claude_cli_not_found", "Claude Code CLI not found.");
                    }

                    ClaudeOptions options = new (claude)
                    {
                        Model = selection.Model,
                        Effort = selection.Effort,
                        ReportContextUsage = true,
                        Authentication = BuildClaudeProfile()
                    };
                    return new global::Parley.Core.Claude.ClaudeCodeBackend(_processes, options, _secrets);
                case ProfileKind.Codex:
                    string codex = await CodexCliLocator.LocateAsync(ParleyUserSettings.instance.CodexCliPathOverride);
                    if (string.IsNullOrEmpty(codex))
                    {
                        throw new AgentBackendException("codex_cli_not_found", "Codex CLI not found.");
                    }

                    return CreateCodex(codex, selection);
                default:
                    string model = string.IsNullOrEmpty(selection.Model) ? _profile.Model : selection.Model;
                    if (string.IsNullOrWhiteSpace(model))
                    {
                        throw new AgentBackendException("openai_model_required", "Select a model in the Parley toolbar or profile.");
                    }

                    Uri endpoint = new (LocalBaseUrl(_profile));
                    string reference = SecretStores.Key(_profile.Id, SecretFields.LocalApiKey);
                    string secret = await _secrets.GetAsync(reference, cancellationToken);
                    OpenAiCompatibleOptions openAi = new (endpoint, model)
                    {
                        SecretReference = string.IsNullOrWhiteSpace(secret) ? null : reference,
                        SystemPrompt = string.IsNullOrWhiteSpace(selection.Instructions)
                            ? "You are Parley, a coding assistant in Unity. Use project-relative paths."
                            : selection.Instructions,
                        TextToolCalls = _profile.TextToolCalls,
                        Vision = _profile.Vision,
                        ContextWindow = _profile.ContextWindow,
                        MaxTokens = _profile.MaxTokens,
                        MaxRounds = _profile.MaxTurns,
                        Temperature = _profile.Temperature
                    };
                    return new OpenAiCompatibleBackend(openAi, Http, _secrets);
            }
        }

        public static string LocalBaseUrl(ParleyProfile profile) => string.IsNullOrWhiteSpace(profile.LocalBaseUrl)
            ? LocalPresets.DefaultBaseUrl(profile.Preset)
            : profile.LocalBaseUrl;

        public async Task<BackendModelCatalog> ReadCliModelsAsync(CancellationToken cancellationToken)
        {
            var selection = ((string)null, (string)null, (string)null);
            await using PortableBackend backend = await CreateAsync(selection, cancellationToken);
            string workingDirectory = ProjectPaths.Root;
            if (backend is global::Parley.Core.Claude.ClaudeCodeBackend claude)
            {
                return await claude.ReadModelsAsync(workingDirectory, cancellationToken);
            }

            var codex = (global::Parley.Core.Codex.CodexBackend)backend;
            return await codex.ReadModelsAsync(workingDirectory, cancellationToken);
        }

        public async Task<PlanLimitsReported> ReadPlanLimitsAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_profile.Kind == ProfileKind.Codex && _profile.CodexAuthMethod == CodexAuthMethod.ApiKey)
            {
                return new PlanLimitsReported(null, null, Unavailable: true);
            }

            var selection = ((string)null, (string)null, (string)null);
            await using PortableBackend backend = await CreateAsync(selection, cancellationToken);
            string workingDirectory = ProjectPaths.Root;
            if (backend is global::Parley.Core.Claude.ClaudeCodeBackend claude)
            {
                return await claude.ReadPlanLimitsAsync(workingDirectory, cancellationToken);
            }

            var codex = (global::Parley.Core.Codex.CodexBackend)backend;
            return await codex.ReadPlanLimitsAsync(workingDirectory, cancellationToken);
        }

        private PortableBackend CreateCodex(string executable, (string Model, string Effort, string Instructions) selection)
        {
            CodexOptions options = BuildCodexOptions(executable, selection);
            return new global::Parley.Core.Codex.CodexBackend(_processes, options);
        }

        internal CodexOptions BuildCodexOptions(string executable, (string Model, string Effort, string Instructions) selection)
        {
            CodexApiKey apiKey = null;
            if (_profile.CodexAuthMethod == CodexAuthMethod.ApiKey)
            {
                string key = SecretStores.Key(_profile.Id, SecretFields.OpenAiApiKey);
                apiKey = new CodexApiKey(key, _secrets, new CodexCredentialsHome());
            }

            return new CodexOptions(executable, selection.Model, apiKey)
            {
                ReasoningEffort = selection.Effort,
                NativeHome = CodexEnvironment.Home(_profile),
                ThreadDeveloperInstructions = selection.Instructions,
                UseNativeToolPolicy = true
            };
        }

        private ClaudeAuthProfile BuildClaudeProfile() => new ()
        {
            Method = (global::Parley.Core.Claude.ClaudeAuthMethod)_profile.AuthMethod,
            SecretPrefix = _profile.Id,
            ConfigDirectory = ResolveOptionalPath(_profile.ConfigDir),
            LoginEmail = _profile.LoginEmail,
            BaseUrl = _profile.BaseUrl,
            ApiKeyHelper = _profile.ApiKeyHelper,
            BedrockCredentials = (ClaudeBedrockCredentials)_profile.BedrockCredentials,
            AwsRegion = _profile.AwsRegion,
            AwsProfile = _profile.AwsProfile,
            BedrockBaseUrl = _profile.BedrockBaseUrl,
            VertexRegion = _profile.VertexRegion,
            VertexProjectId = _profile.VertexProjectId,
            GoogleCredentialsPath = ResolveOptionalPath(_profile.GoogleCredentialsPath),
            FoundryResource = _profile.FoundryResource,
            FoundryBaseUrl = _profile.FoundryBaseUrl,
            FoundryUseEntraId = _profile.FoundryUseEntraId,
            AnthropicProfile = _profile.AnthropicProfile
        };

        private static string ResolveOptionalPath(string path) =>
            string.IsNullOrWhiteSpace(path) ? null : ProjectPaths.Resolve(path);

        private sealed class CodexCredentialsHome : ICodexTemporaryHome
        {
            public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

            public CodexCredentialsHome() => Directory.CreateDirectory(DirectoryPath);

            public ValueTask DisposeAsync()
            {
                Directory.Delete(DirectoryPath, true);
                return default;
            }
        }
    }
}
