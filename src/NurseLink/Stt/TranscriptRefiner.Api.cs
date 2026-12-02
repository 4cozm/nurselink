using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;
using NurseLink.Models;

namespace NurseLink.Stt;

public sealed record AnalyzeResult(
    string Text,
    List<BoardAction> Actions,
    bool TextChanged,
    double ElapsedMs,
    string? Error,
    long CacheReadTokens = 0,
    long CacheWriteTokens = 0)
{
    /// <summary>첫 번째 "새 업무"의 담당 (직접 입력 등 업무 하나만 만들 때)</summary>
    public BoardAction? FirstCreate => Actions.FirstOrDefault(a => a.Kind == BoardActionKind.Create);
}

public static partial class TranscriptRefiner
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(6);

    private static AnthropicClient? _client;
    private static string? _clientKey;

    private static readonly string[] RoleNames = Enum.GetNames<NurseRole>();

    private static readonly object AssigneeSchema = new
    {
        type = "array",
        items = new
        {
            type = "object",
            properties = new
            {
                role = new { type = "string", @enum = RoleNames },
                priority = new { type = "integer", @enum = new[] { 1, 2 } },
            },
            required = new[] { "role", "priority" },
            additionalProperties = false,
        },
    };

    private static readonly Dictionary<string, JsonElement> Schema = new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["properties"] = JsonSerializer.SerializeToElement(new
        {
            actions = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    properties = new
                    {
                        kind = new { type = "string", @enum = new[] { "create", "update", "comment" } },
                        task_ref = new { type = "integer", description = "update/comment 대상 open_tasks 번호, 아니면 0" },
                        state = new { type = "string", @enum = new[] { "", "Acknowledged", "InProgress", "Done", "Canceled" } },
                        text = new { type = "string" },
                        assignees = AssigneeSchema,
                        needs_review = new { type = "boolean" },
                        note = new { type = "string" },
                        segments = new
                        {
                            type = "array",
                            items = new
                            {
                                type = "object",
                                properties = new
                                {
                                    text = new { type = "string" },
                                    roles = new { type = "array", items = new { type = "string", @enum = RoleNames } },
                                },
                                required = new[] { "text", "roles" },
                                additionalProperties = false,
                            },
                        },
                        reminders = new
                        {
                            type = "array",
                            items = new
                            {
                                type = "object",
                                properties = new
                                {
                                    phrase = new { type = "string" },
                                    title = new { type = "string" },
                                    minutes_later = new { type = "integer" },
                                    clock_time = new { type = "string" },
                                    target = new { type = "string", @enum = new[] { "speaker", "assignees" } },
                                },
                                required = new[] { "phrase", "title", "minutes_later", "clock_time", "target" },
                                additionalProperties = false,
                            },
                        },
                    },
                    required = new[] { "kind", "task_ref", "state", "text", "assignees", "needs_review", "note", "segments", "reminders" },
                    additionalProperties = false,
                },
            },
        }),
        ["required"] = JsonSerializer.SerializeToElement(new[] { "actions" }),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
    };

    /// <summary>API 키가 있으면 다듬기·배정·보드 조작을 쓸 수 있음</summary>
    public static bool IsAvailable => AppSession.Settings.HasAnthropicKey;

    /// <param name="refine">true = 음성 전사 다듬기까지, false = 직접 입력한 글이라 그대로</param>
    /// <param name="openTasks">AI 가 "기존 업무"로 참고할 열린 업무들. null 이면 보드 조작 없이 새 업무만.</param>
    public static async Task<AnalyzeResult> AnalyzeAsync(string text, NurseRole from, bool refine,
        IReadOnlyList<NurseTask>? openTasks = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        AnalyzeResult Fallback(string? error) => new(text,
            [new BoardAction
            {
                Kind = BoardActionKind.Create,
                Text = text,
                Assignees = from.DefaultAssignees(),
                NeedsReview = error != null,
                Note = error != null ? "AI 배정 실패 — 담당을 확인하세요" : null,
            }],
            false, sw.Elapsed.TotalMilliseconds, error);

        if (string.IsNullOrWhiteSpace(text)) return Fallback(null);
        var key = AppSession.Settings.GetAnthropicKey();
        if (string.IsNullOrEmpty(key)) return Fallback(null);

        var tasks = openTasks ?? [];
        var boardControl = openTasks != null;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);

            var context = string.Join("\n", tasks.Select((t, i) =>
                $"{i + 1}. [{t.State.Label()}] {t.FromUser}({t.FromRole}) → " +
                $"{string.Join(", ", t.Assignees.Select(a => a.Priority > 1 ? $"{a.Role}(2)" : a.Role.ToString()))} : {t.Text}"));

            var response = await Client(key).Messages.Create(new MessageCreateParams
            {
                Model = AppSession.Settings.ClaudeModel,
                MaxTokens = 2048,
                // 짧은 교정·분류 작업이라 깊게 생각할 필요 없음 → 빠르게
                Thinking = new ThinkingConfigDisabled(),
                OutputConfig = new OutputConfig
                {
                    Effort = Effort.Low,
                    Format = new JsonOutputFormat { Schema = Schema },
                },
                System = CachedSystem(),
                Messages =
                [
                    new UserMessageParam
                    {
                        Content = $"<open_tasks>\n{(context.Length > 0 ? context : "(없음)")}\n</open_tasks>\n" +
                                  $"from={from}, refine={(refine ? "true" : "false")}, board_control={(boardControl ? "true" : "false")}, now={DateTime.Now:HH:mm}\n" +
                                  $"<message>{text}</message>",
                    },
                ],
            }, timeout.Token);

            if (response.StopReason == StopReason.Refusal) return Fallback("Claude가 처리를 거절했습니다.");

            var json = string.Concat(response.Content.Select(b => b.Value).OfType<TextBlock>().Select(t => t.Text));
            var parsed = JsonSerializer.Deserialize<Reply>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (parsed == null) return Fallback("Claude 응답을 읽지 못했습니다.");

            var actions = new List<BoardAction>();
            foreach (var a in parsed.Actions ?? [])
            {
                var target = a.TaskRef >= 1 && a.TaskRef <= tasks.Count ? tasks[a.TaskRef - 1] : null;
                switch (a.Kind)
                {
                    case "update" when boardControl && target != null && Enum.TryParse<TaskState>(a.State, out var state):
                        actions.Add(new BoardAction { Kind = BoardActionKind.Update, TaskId = target.Id, TaskText = target.Text, State = state });
                        break;

                    case "comment" when boardControl && target != null && !string.IsNullOrWhiteSpace(a.Text):
                        actions.Add(new BoardAction { Kind = BoardActionKind.Comment, TaskId = target.Id, TaskText = target.Text, Text = a.Text.Trim() });
                        break;

                    case "create":
                        var assignees = (a.Assignees ?? [])
                            .Where(x => Enum.TryParse<NurseRole>(x.Role, out _))
                            .Select(x => new Assignment(Enum.Parse<NurseRole>(x.Role!), x.Priority <= 1 ? 1 : 2))
                            .ToList();
                        var review = a.NeedsReview;
                        if (assignees.Count == 0)
                        {
                            assignees = from.DefaultAssignees();
                            review = true;
                        }
                        // 직접 입력(refine=false)이고 업무가 하나면 사용자가 쓴 글 그대로
                        var createText = !refine && (parsed.Actions?.Count ?? 0) == 1 || string.IsNullOrWhiteSpace(a.Text) ? text : a.Text.Trim();
                        var reminders = ParseReminders(a.Reminders, from, assignees);
                        actions.Add(new BoardAction
                        {
                            Kind = BoardActionKind.Create,
                            Text = createText,
                            Assignees = assignees,
                            NeedsReview = review,
                            Note = string.IsNullOrWhiteSpace(a.Note) ? null : a.Note.Trim(),
                            Segments = ParseSegments(a.Segments, assignees),
                            Reminders = reminders,
                            TimePhrases = reminders.Select(r => r.Phrase).Where(p => p.Length > 0).Distinct().ToList(),
                        });
                        break;
                }
            }
            if (actions.Count == 0) return Fallback("Claude가 할 일을 찾지 못했습니다.");

            // 응답 속도를 위해 전체 문장은 받지 않음 — 원문을 그대로 돌려주고, 다듬은 글은 각 동작에 들어 있음
            return new(text, actions, actions.Any(a => a.Text.Trim() != text.Trim()), sw.Elapsed.TotalMilliseconds, null,
                response.Usage.CacheReadInputTokens ?? 0, response.Usage.CacheCreationInputTokens ?? 0);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Fallback("Claude 응답이 늦어 원문을 사용합니다.");
        }
        catch (AnthropicUnauthorizedException)
        {
            return Fallback("Claude API 키가 올바르지 않습니다.");
        }
        catch (AnthropicRateLimitException)
        {
            return Fallback("Claude 사용량 한도에 걸렸습니다.");
        }
        catch (AnthropicApiException ex)
        {
            return Fallback("Claude 오류: " + ex.Message);
        }
        catch (JsonException)
        {
            return Fallback("Claude 응답 형식이 올바르지 않습니다.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fallback("Claude 연결 실패: " + ex.Message);
        }
    }

    /// <summary>
    /// 지시문 + 용어 목록은 매번 똑같으므로 캐시 (1시간). 두 번째 요청부터는 지시문을 다시 읽지 않아 빠르고 저렴함.
    /// 여기에 시간·ID 같은 매번 바뀌는 값을 넣으면 캐시가 깨지니 주의.
    /// </summary>
    private static List<TextBlockParam> CachedSystem() =>
    [
        new()
        {
            Text = Instructions + "\n\n용어 목록: " + string.Join(", ", AppSession.Keyterms),
            CacheControl = new CacheControlEphemeral { Ttl = Ttl.Ttl1h },
        },
    ];

    /// <summary>
    /// 로그인 직후 한 번 호출해 캐시를 미리 데워 둠 → 첫 음성부터 빠르게.
    /// 답은 1 토큰만 받고 버림 — 지시문(+출력 형식)이 캐시에 올라가는 게 목적.
    /// </summary>
    public static async Task<string?> WarmUpAsync()
    {
        var key = AppSession.Settings.GetAnthropicKey();
        if (string.IsNullOrEmpty(key)) return "no key";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await Client(key).Messages.Create(new MessageCreateParams
            {
                Model = AppSession.Settings.ClaudeModel,
                MaxTokens = 1, // 0 은 구조화 출력과 함께 쓰면 400 → 1 토큰만 받고 버림
                Thinking = new ThinkingConfigDisabled(),
                OutputConfig = new OutputConfig
                {
                    Effort = Effort.Low,
                    Format = new JsonOutputFormat { Schema = Schema },
                },
                System = CachedSystem(),
                Messages = [new UserMessageParam { Content = "warmup" }],
            }, timeout.Token);
            return null;
        }
        catch (Exception ex)
        {
            // 미리 데우기는 실패해도 상관없음 (첫 요청이 조금 느릴 뿐)
            return ex.Message;
        }
    }

    private static AnthropicClient Client(string key)
    {
        if (_client != null && _clientKey == key) return _client;
        _client = new AnthropicClient { ApiKey = key, MaxRetries = 1 };
        _clientKey = key;
        return _client;
    }

    private sealed class Reply
    {
        public List<ReplyAction>? Actions { get; set; }
    }

    private sealed class ReplyAction
    {
        public string? Kind { get; set; }
        [JsonPropertyName("task_ref")]
        public int TaskRef { get; set; }
        public string? State { get; set; }
        public string? Text { get; set; }
        public List<ReplyAssignee>? Assignees { get; set; }
        [JsonPropertyName("needs_review")]
        public bool NeedsReview { get; set; }
        public string? Note { get; set; }
        public List<ReplySegment>? Segments { get; set; }
        public List<ReplyReminder>? Reminders { get; set; }
    }

    /// <summary>역할별 몫. 서로 다른 역할 묶음이 2개 이상일 때만 의미가 있으므로 아니면 비움.</summary>
    private static List<TaskSegment> ParseSegments(List<ReplySegment>? raw, List<Assignment> assignees)
    {
        var allowed = assignees.Select(a => a.Role).ToHashSet();
        var list = (raw ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s.Text))
            .Select(s => new TaskSegment
            {
                Text = s.Text!.Trim(),
                Roles = (s.Roles ?? []).Where(r => Enum.TryParse<NurseRole>(r, out var role) && allowed.Contains(role))
                    .Select(Enum.Parse<NurseRole>).Distinct().ToList(),
            })
            .ToList();
        var groups = list.Where(s => s.Roles.Count > 0).Select(s => string.Join(",", s.Roles.OrderBy(r => r))).Distinct().Count();
        return groups >= 2 ? list : [];
    }

    /// <summary>"30분 뒤" / "2시에" → 실제 시각. 대상: 말한 사람 본인 또는 업무 담당(1순위).</summary>
    private static List<ReminderDraft> ParseReminders(List<ReplyReminder>? raw, NurseRole from, List<Assignment> assignees)
    {
        var now = DateTimeOffset.Now;
        var result = new List<ReminderDraft>();
        foreach (var r in raw ?? [])
        {
            DateTimeOffset due;
            if (r.MinutesLater > 0)
            {
                due = now.AddMinutes(Math.Min(r.MinutesLater, 24 * 60));
            }
            else if (TimeSpan.TryParse(r.ClockTime, out var clock) && clock < TimeSpan.FromDays(1))
            {
                due = new DateTimeOffset(now.Date + clock, now.Offset);
                if (due <= now) due = due.AddDays(1); // 이미 지난 시각이면 다음 날
            }
            else continue; // 시각이 분명하지 않으면 알림을 만들지 않음

            var roles = r.Target == "speaker"
                ? [from]
                : assignees.Where(a => a.Priority <= 1).Select(a => a.Role).DefaultIfEmpty(from).Distinct().ToList();
            result.Add(new ReminderDraft
            {
                Title = string.IsNullOrWhiteSpace(r.Title) ? "알림" : r.Title.Trim(),
                Phrase = r.Phrase?.Trim() ?? "",
                DueAt = due,
                Roles = roles,
            });
        }
        return result;
    }

    private sealed class ReplySegment
    {
        public string? Text { get; set; }
        public List<string>? Roles { get; set; }
    }

    private sealed class ReplyReminder
    {
        public string? Phrase { get; set; }
        public string? Title { get; set; }
        [JsonPropertyName("minutes_later")]
        public int MinutesLater { get; set; }
        [JsonPropertyName("clock_time")]
        public string? ClockTime { get; set; }
        public string? Target { get; set; }
    }

    private sealed class ReplyAssignee
    {
        public string? Role { get; set; }
        public int Priority { get; set; } = 1;
    }
}
