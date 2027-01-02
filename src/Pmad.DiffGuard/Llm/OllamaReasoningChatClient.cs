using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OllamaSharp.Models.Chat;
using Pmad.AI;
using Pmad.AI.Reasoning;

namespace Pmad.DiffGuard.Llm;

/// <summary>
/// Lazily discovers Ollama model thinking capabilities via <c>POST /api/show</c>
/// and applies <see cref="ReasoningOptionsChatClient"/> with <see cref="OllamaThinkingEffortMapper"/>.
/// </summary>
internal sealed class OllamaReasoningChatClient : DelegatingChatClient
{
    private static readonly TimeSpan ShowTimeout = TimeSpan.FromSeconds(5);

    private readonly HttpClient _httpClient;
    private readonly string _modelId;
    private readonly ReasoningEffort _defaultEffort;
    private readonly SemaphoreSlim _initLock = new(1, 1);

    private IChatClient? _configuredClient;
    private bool _initialized;

    public OllamaReasoningChatClient(
        IChatClient innerClient,
        HttpClient httpClient,
        string modelId,
        ReasoningEffort defaultEffort)
        : base(innerClient ?? throw new ArgumentNullException(nameof(innerClient)))
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _modelId = modelId ?? throw new ArgumentNullException(nameof(modelId));
        _defaultEffort = defaultEffort;
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var client = await EnsureConfiguredClientAsync(cancellationToken).ConfigureAwait(false);
        return await client.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var client = await EnsureConfiguredClientAsync(cancellationToken).ConfigureAwait(false);
        await foreach (var update in client.GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
        {
            yield return update;
        }
    }

    private async Task<IChatClient> EnsureConfiguredClientAsync(CancellationToken cancellationToken)
    {
        if (_initialized && _configuredClient != null)
        {
            return _configuredClient;
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized && _configuredClient != null)
            {
                return _configuredClient;
            }

            var capability = await FetchThinkingCapabilityAsync(cancellationToken).ConfigureAwait(false);

            _configuredClient = new ChatClientBuilder(InnerClient)
                .UseReasoningOptions(opt =>
                {
                    opt.ModelId = _modelId;
                    opt.DefaultEffort = _defaultEffort;
                    opt.SupportsReasoning = capability.SupportsThinking;
                    opt.PopulateChatOptionsReasoning = false;
                    opt.SuppressUnsupportedTemperature = true;
                    opt.ConfigureProviderOptions = (chatOpts, requestedEffort, _) =>
                    {
                        if (!requestedEffort.HasValue)
                        {
                            return;
                        }

                        var mapped = OllamaThinkingEffortMapper.MapThinkingEffort(requestedEffort.Value, capability);
                        if (mapped is null)
                        {
                            return;
                        }

                        var thinkValue = mapped switch
                        {
                            bool b => new ThinkValue(b),
                            string s => new ThinkValue(s),
                            _ => (ThinkValue?)null
                        };

                        if (!thinkValue.HasValue)
                        {
                            return;
                        }

                        var existingFactory = chatOpts.RawRepresentationFactory;
                        chatOpts.RawRepresentationFactory = client =>
                        {
                            var request = existingFactory?.Invoke(client) as ChatRequest ?? new ChatRequest();
                            request.Think = thinkValue.Value;
                            return request;
                        };
                    };
                })
                .Build();

            _initialized = true;
            return _configuredClient;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task<ModelThinkingCapability> FetchThinkingCapabilityAsync(CancellationToken cancellationToken)
    {
        using var showCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        showCts.CancelAfter(ShowTimeout);

        try
        {
            var payload = $"{{\"name\":{JsonSerializer.Serialize(_modelId)}}}";
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await _httpClient.PostAsync("api/show", content, showCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return ModelThinkingCapability.None;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(showCts.Token).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: showCts.Token).ConfigureAwait(false);
            return OllamaShowParser.ParseThinkingCapability(doc.RootElement);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return ModelThinkingCapability.None;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _configuredClient?.Dispose();
            _initLock.Dispose();
        }

        base.Dispose(disposing);
    }
}
