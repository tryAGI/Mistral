using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Meai = Microsoft.Extensions.AI;

namespace Mistral;

public partial class MistralClient : Meai.IChatClient
{
    private Meai.ChatClientMetadata? _chatMetadata;

    object? Meai.IChatClient.GetService(Type serviceType, object? serviceKey)
    {
        ArgumentNullException.ThrowIfNull(serviceType);

        return
            serviceKey is not null ? null :
            serviceType == typeof(Meai.ChatClientMetadata) ? (_chatMetadata ??= new(nameof(MistralClient), BaseUri)) :
            serviceType.IsInstanceOfType(this) ? this :
            null;
    }

    async Task<Meai.ChatResponse> Meai.IChatClient.GetResponseAsync(
        IEnumerable<Meai.ChatMessage> messages,
        Meai.ChatOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var request = CreateRequest(messages, options);
        var response = await Chat.ChatCompletionAsync(
            request: request,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return CreateChatResponse(response, options?.ModelId);
    }

    async IAsyncEnumerable<Meai.ChatResponseUpdate> Meai.IChatClient.GetStreamingResponseAsync(
        IEnumerable<Meai.ChatMessage> messages,
        Meai.ChatOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var request = CreateRequest(messages, options);
        request.Stream = true;

        var toolCallBuilders = new Dictionary<int, (string Id, string Name, StringBuilder Args)>();

        await foreach (var completionEvent in Chat.ChatCompletionAsStreamAsync(
            request: request,
            cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            var chunk = completionEvent.Data;
            var choice = chunk.Choices.Count > 0 ? chunk.Choices[0] : null;

            var update = new Meai.ChatResponseUpdate
            {
                ResponseId = chunk.Id,
                ModelId = chunk.Model,
                RawRepresentation = chunk,
                Role = Meai.ChatRole.Assistant,
            };

            if (choice is not null)
            {
                // Text content
                var textContent = ExtractText(choice.Delta.Content);
                if (!string.IsNullOrEmpty(textContent))
                {
                    update.Contents.Add(new Meai.TextContent(textContent)
                    {
                        RawRepresentation = choice.Delta,
                    });
                }

                // Tool call chunks - accumulate by index
                if (choice.Delta.ToolCalls is { Count: > 0 } deltaToolCalls)
                {
                    foreach (var tc in deltaToolCalls)
                    {
                        var index = tc.Index ?? 0;
                        if (!toolCallBuilders.TryGetValue(index, out var builder))
                        {
                            builder = (
                                Id: tc.Id ?? string.Empty,
                                Name: tc.Function.Name ?? string.Empty,
                                Args: new StringBuilder());
                            toolCallBuilders[index] = builder;
                        }
                        else
                        {
                            if (!string.IsNullOrEmpty(tc.Id))
                                builder.Id = tc.Id!;
                            if (!string.IsNullOrEmpty(tc.Function.Name))
                                builder.Name = tc.Function.Name;
                            toolCallBuilders[index] = builder;
                        }

                        // Extract argument string from AnyOf
                        string? argFragment = null;
                        if (tc.Function.Arguments.IsValue2)
                            argFragment = tc.Function.Arguments.Value2;

                        if (!string.IsNullOrEmpty(argFragment))
                        {
                            toolCallBuilders[index].Args.Append(argFragment);
                        }
                    }
                }

                // Finish reason - emit accumulated tool calls
                update.FinishReason = ToFinishReason(choice.FinishReason);
                if (choice.FinishReason is not null && toolCallBuilders.Count > 0)
                {
                    foreach (var (_, accumulated) in toolCallBuilders)
                    {
                        var argsStr = accumulated.Args.ToString();
                        update.Contents.Add(new Meai.FunctionCallContent(
                            accumulated.Id, accumulated.Name,
                            !string.IsNullOrEmpty(argsStr) ? ParseArguments(new AnyOf<object, string>(argsStr)) : null));
                    }
                    toolCallBuilders.Clear();
                }
            }

            if (chunk.Usage is { } usage)
            {
                update.Contents.Add(new Meai.UsageContent(CreateUsageDetails(usage))
                {
                    RawRepresentation = usage,
                });
            }

            yield return update;
        }
    }

    private static ChatCompletionRequest CreateRequest(
        IEnumerable<Meai.ChatMessage> messages,
        Meai.ChatOptions? options)
    {
        var requestMessages = new List<MessagesItem>();

        if (!string.IsNullOrWhiteSpace(options?.Instructions))
        {
            requestMessages.Add(new SystemMessage
            {
                Role = "system",
                Content = options!.Instructions!,
            });
        }

        foreach (var message in messages)
        {
            requestMessages.Add(ToMistralMessage(message));
        }

        var request = options?.RawRepresentationFactory?.Invoke(null!) as ChatCompletionRequest;
        if (request is null)
        {
            request = new ChatCompletionRequest
            {
                Model = options?.ModelId ?? "mistral-small-latest",
                Messages = requestMessages,
            };
        }
        else
        {
            request.Model ??= options?.ModelId ?? "mistral-small-latest";
            request.Messages ??= [];
            foreach (var message in requestMessages)
            {
                request.Messages.Add(message);
            }
        }

        ApplyOptions(request, options);
        return request;
    }

    private static MessagesItem ToMistralMessage(Meai.ChatMessage message)
    {
        if (message.Role == Meai.ChatRole.System)
        {
            return new SystemMessage
            {
                Role = "system",
                Content = string.Concat(message.Contents.OfType<Meai.TextContent>().Select(tc => tc.Text)),
            };
        }

        if (message.Role == Meai.ChatRole.Tool)
        {
            var functionResult = message.Contents.OfType<Meai.FunctionResultContent>().FirstOrDefault();
            return new ToolMessage
            {
                Role = "tool",
                Content = ToResultString(functionResult),
                ToolCallId = functionResult?.CallId,
            };
        }

        if (message.Role == Meai.ChatRole.Assistant)
        {
            var toolCalls = message.Contents.OfType<Meai.FunctionCallContent>().ToList();
            var text = string.Concat(message.Contents.OfType<Meai.TextContent>().Select(tc => tc.Text));

            var assistantMessage = new AssistantMessage
            {
                Role = "assistant",
            };
            if (!string.IsNullOrEmpty(text))
            {
                assistantMessage.Content = text;
            }

            if (toolCalls.Count > 0)
            {
                assistantMessage.ToolCalls = toolCalls.Select(tc => new ToolCall
                {
                    Id = tc.CallId,
                    Type = ToolTypes.Function,
                    Function = new FunctionCall
                    {
                        Name = tc.Name,
                        Arguments = tc.Arguments is { } args
                            ? new AnyOf<object, string>(SerializeArguments(args))
                            : new AnyOf<object, string>("{}"),
                    },
                }).ToList();
            }

            return assistantMessage;
        }

        // User message
        var contents = new List<ContentChunk>();
        foreach (var item in message.Contents)
        {
            switch (item)
            {
                case Meai.TextContent textContent:
                    contents.Add(new TextChunk { Text = textContent.Text });
                    break;

                case Meai.DataContent dataContent when dataContent.HasTopLevelMediaType("image"):
                    if (dataContent.Uri is { } uri)
                    {
                        contents.Add(new ImageURLChunk
                        {
                            ImageUrl = new ImageURL { Url = uri.ToString() },
                        });
                    }
                    else if (dataContent.Data is { } data)
                    {
                        var mediaType = dataContent.MediaType ?? "image/png";
                        contents.Add(new ImageURLChunk
                        {
                            ImageUrl = new ImageURL
                            {
                                Url = $"data:{mediaType};base64,{Convert.ToBase64String(data.ToArray())}",
                            },
                        });
                    }
                    break;

                case Meai.DataContent audioContent when audioContent.HasTopLevelMediaType("audio"):
                    if (audioContent.Uri is { } audioUri)
                    {
                        contents.Add(new AudioChunk
                        {
                            InputAudio = new AnyOf<string, byte[]>(audioUri.ToString()),
                        });
                    }
                    else if (audioContent.Data is { } audioData)
                    {
                        var mediaType = audioContent.MediaType ?? "audio/wav";
                        contents.Add(new AudioChunk
                        {
                            InputAudio = new AnyOf<string, byte[]>(
                                $"data:{mediaType};base64,{Convert.ToBase64String(audioData.ToArray())}"),
                        });
                    }
                    break;

                case Meai.TextReasoningContent:
                case Meai.UsageContent:
                    break;
            }
        }

        if (contents.Count == 1 && contents[0].IsText)
        {
            return new UserMessage
            {
                Role = "user",
                Content = contents[0].Text!.Text,
            };
        }

        return new UserMessage
        {
            Role = "user",
            Content = contents,
        };
    }

    private static void ApplyOptions(ChatCompletionRequest request, Meai.ChatOptions? options)
    {
        if (options is null)
        {
            return;
        }

        request.Temperature ??= options.Temperature;
        request.TopP ??= options.TopP;
        request.MaxTokens ??= options.MaxOutputTokens;
        request.RandomSeed ??= ToInt32(options.Seed);

        if (request.Stop is null && options.StopSequences is { Count: > 0 } stopSequences)
        {
            request.Stop = stopSequences.Count == 1
                ? new AnyOf<string, IList<string>>(stopSequences[0])
                : new AnyOf<string, IList<string>>(stopSequences.ToList());
        }

        if (request.ResponseFormat is null && options.ResponseFormat is Meai.ChatResponseFormatJson jsonFormat)
        {
            if (jsonFormat.Schema is JsonElement schema &&
                schema.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
            {
                request.ResponseFormat = new ResponseFormat
                {
                    Type = ResponseFormats.JsonSchema,
                    JsonSchema = new JsonSchema
                    {
                        Name = jsonFormat.SchemaName ?? "response",
                        Description = jsonFormat.SchemaDescription,
                        SchemaDefinition = schema,
                        Strict = true,
                    },
                };
            }
            else
            {
                request.ResponseFormat = new ResponseFormat
                {
                    Type = ResponseFormats.JsonObject,
                };
            }
        }

        ApplyTools(request, options);
    }

    private static void ApplyTools(ChatCompletionRequest request, Meai.ChatOptions options)
    {
        if (options.ToolMode is Meai.NoneChatToolMode)
        {
            request.ToolChoice = new AnyOf<ToolChoice2, ToolChoiceEnum?>(ToolChoiceEnum.None);
            return;
        }

        if (options.Tools is { Count: > 0 } aiTools)
        {
            request.Tools ??= [];
            foreach (var tool in aiTools)
            {
                if (tool is not Meai.AIFunction function)
                {
                    throw new NotSupportedException(
                        $"Tool type '{tool.GetType().Name}' is not supported by Mistral. Only function tools are supported.");
                }

                request.Tools.Add(new Tool3
                {
                    Type = ToolTypes.Function,
                    Function = new Function
                    {
                        Name = function.Name,
                        Description = function.Description,
                        Parameters = function.JsonSchema.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                            ? new object()
                            : function.JsonSchema,
                    },
                });
            }
        }

        if (options.ToolMode is Meai.RequiredChatToolMode requiredToolMode)
        {
            if (!string.IsNullOrWhiteSpace(requiredToolMode.RequiredFunctionName))
            {
                request.ToolChoice = new AnyOf<ToolChoice2, ToolChoiceEnum?>(new ToolChoice2
                {
                    Type = ToolTypes.Function,
                    Function = new FunctionName { Name = requiredToolMode.RequiredFunctionName! },
                });
            }
            else
            {
                request.ToolChoice = new AnyOf<ToolChoice2, ToolChoiceEnum?>(ToolChoiceEnum.Any);
            }
        }
    }

    private static Meai.ChatResponse CreateChatResponse(ChatCompletionResponse response, string? requestedModelId)
    {
        var responseBase = response.Base?.ResponseBase;
        var choices = response.Response1?.Choices;
        var choice = choices is { Count: > 0 } ? choices[0] : null;

        var responseMessage = new Meai.ChatMessage
        {
            Role = Meai.ChatRole.Assistant,
            RawRepresentation = response,
        };

        if (choice is not null)
        {
            AddAssistantContents(responseMessage.Contents, choice.Message);
        }

        var chatResponse = new Meai.ChatResponse(responseMessage)
        {
            ResponseId = responseBase?.Id,
            ModelId = responseBase?.Model ?? requestedModelId,
            FinishReason = choice is not null ? ToFinishReason(choice.FinishReason) : null,
            Usage = responseBase?.Usage is { } usage ? CreateUsageDetails(usage) : null,
            RawRepresentation = response,
        };

        return chatResponse;
    }

    private static void AddAssistantContents(IList<Meai.AIContent> contents, AssistantMessage message)
    {
        var textContent = ExtractText(message.Content);
        if (!string.IsNullOrEmpty(textContent))
        {
            contents.Add(new Meai.TextContent(textContent)
            {
                RawRepresentation = message,
            });
        }

        if (message.ToolCalls is { Count: > 0 } toolCalls)
        {
            foreach (var toolCall in toolCalls)
            {
                contents.Add(new Meai.FunctionCallContent(
                    callId: toolCall.Id ?? string.Empty,
                    name: toolCall.Function.Name,
                    arguments: ParseArguments(toolCall.Function.Arguments))
                {
                    RawRepresentation = toolCall,
                });
            }
        }
    }

    private static string? ExtractText(AnyOf<string, object, IList<ContentChunk>>? content)
    {
        if (content is null)
        {
            return null;
        }

        if (content.Value.IsValue1)
        {
            return content.Value.Value1;
        }

        if (content.Value.IsValue3)
        {
            return string.Concat(content.Value.Value3!
                .Where(c => c.IsText)
                .Select(c => c.Text!.Text));
        }

        return null;
    }

    private static string? ExtractText(AnyOf<string, IList<ContentChunk>>? content)
    {
        if (content is null)
        {
            return null;
        }

        if (content.Value.IsValue1)
        {
            return content.Value.Value1;
        }

        if (content.Value.IsValue2)
        {
            return string.Concat(content.Value.Value2!
                .Where(c => c.IsText)
                .Select(c => c.Text!.Text));
        }

        return null;
    }

    private static Dictionary<string, object?>? ParseArguments(AnyOf<object, string> arguments)
    {
        if (arguments.IsValue2 && arguments.Value2 is { } argsString)
        {
            if (string.IsNullOrWhiteSpace(argsString) || argsString is "{}")
            {
                return null;
            }

            try
            {
                using var document = JsonDocument.Parse(argsString);
                var element = document.RootElement;
                if (element.ValueKind == JsonValueKind.Object)
                {
                    var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var property in element.EnumerateObject())
                    {
                        dict[property.Name] = property.Value.Clone();
                    }

                    return dict;
                }
            }
            catch (JsonException)
            {
                return null;
            }
        }

        if (arguments.IsValue1 && arguments.Value1 is JsonElement jsonElement)
        {
            if (jsonElement.ValueKind == JsonValueKind.Object)
            {
                var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var property in jsonElement.EnumerateObject())
                {
                    dict[property.Name] = property.Value;
                }

                return dict;
            }
        }

        return null;
    }

    private static string ToResultString(Meai.FunctionResultContent? functionResult)
    {
        if (functionResult is null)
        {
            return string.Empty;
        }

        if (functionResult.Result is JsonElement jsonElement)
        {
            return jsonElement.ValueKind == JsonValueKind.String
                ? jsonElement.GetString() ?? string.Empty
                : jsonElement.GetRawText();
        }

        if (functionResult.Result is string text)
        {
            return text;
        }

        if (functionResult.Result is not null)
        {
            return SerializeValue(functionResult.Result);
        }

        return functionResult.Exception?.Message ?? string.Empty;
    }

    private static string SerializeArguments(IEnumerable<KeyValuePair<string, object?>> arguments)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            WriteObject(writer, arguments);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string SerializeValue(object value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            WriteValue(writer, value);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteObject(Utf8JsonWriter writer, IEnumerable<KeyValuePair<string, object?>> values)
    {
        writer.WriteStartObject();
        foreach (var (key, value) in values)
        {
            writer.WritePropertyName(key);
            WriteValue(writer, value);
        }
        writer.WriteEndObject();
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonElement element:
                element.WriteTo(writer);
                break;
            case string text:
                writer.WriteStringValue(text);
                break;
            case bool boolean:
                writer.WriteBooleanValue(boolean);
                break;
            case int number:
                writer.WriteNumberValue(number);
                break;
            case long number:
                writer.WriteNumberValue(number);
                break;
            case float number:
                writer.WriteNumberValue(number);
                break;
            case double number:
                writer.WriteNumberValue(number);
                break;
            case decimal number:
                writer.WriteNumberValue(number);
                break;
            case IReadOnlyDictionary<string, object?> dictionary:
                WriteObject(writer, dictionary);
                break;
            case IDictionary<string, object?> dictionary:
                WriteObject(writer, dictionary);
                break;
            case IEnumerable<object?> items:
                writer.WriteStartArray();
                foreach (var item in items)
                {
                    WriteValue(writer, item);
                }
                writer.WriteEndArray();
                break;
            default:
                writer.WriteStringValue(value.ToString());
                break;
        }
    }

    private static Meai.ChatFinishReason? ToFinishReason(ChatCompletionChoiceFinishReason finishReason) =>
        finishReason switch
        {
            ChatCompletionChoiceFinishReason.Stop => Meai.ChatFinishReason.Stop,
            ChatCompletionChoiceFinishReason.Length => Meai.ChatFinishReason.Length,
            ChatCompletionChoiceFinishReason.ModelLength => Meai.ChatFinishReason.Length,
            ChatCompletionChoiceFinishReason.ToolCalls => Meai.ChatFinishReason.ToolCalls,
            ChatCompletionChoiceFinishReason.Error => new Meai.ChatFinishReason("error"),
            _ => null,
        };

    private static Meai.ChatFinishReason? ToFinishReason(CompletionResponseStreamChoiceFinishReason? finishReason) =>
        finishReason switch
        {
            null => null,
            CompletionResponseStreamChoiceFinishReason.Stop => Meai.ChatFinishReason.Stop,
            CompletionResponseStreamChoiceFinishReason.Length => Meai.ChatFinishReason.Length,
            CompletionResponseStreamChoiceFinishReason.ToolCalls => Meai.ChatFinishReason.ToolCalls,
            CompletionResponseStreamChoiceFinishReason.Error => new Meai.ChatFinishReason("error"),
            _ => null,
        };

    private static Meai.UsageDetails CreateUsageDetails(UsageInfo usage) =>
        new()
        {
            InputTokenCount = usage.PromptTokens,
            OutputTokenCount = usage.CompletionTokens,
            TotalTokenCount = usage.TotalTokens,
        };

    private static int? ToInt32(long? value)
    {
        if (value is null)
        {
            return null;
        }

        if (value < int.MinValue || value > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "The value must fit into a 32-bit integer.");
        }

        return (int)value.Value;
    }
}
