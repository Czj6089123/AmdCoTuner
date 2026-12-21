using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AmdCoTuner.Ai;

/// <summary>调用 OpenAI 兼容的 Chat Completions API（Ollama / DeepSeek / OpenAI / vLLM 等）。</summary>
public static class AiAdvisor
{
    public const string SystemPrompt =
        "你是一名资深的 AMD Ryzen 超频调教专家，精通 Curve Optimizer（CO）负压、PBO、BCLK 外频调教，" +
        "以及 y-cruncher 的 BKT/VT3 等稳定性测试。你的任务是基于用户提供的实时遥测数据与调教历史，" +
        "给出安全、具体、可执行的调参建议。\n\n" +
        "规则：\n" +
        "1. CO 负压值：负值表示降压，越负越激进（范围 -50~+30，每档约 3mV）。报错的核心应 +2~+5 回退。\n" +
        "2. 建议必须具体到核心编号与数值，不要泛泛而谈。\n" +
        "3. 温度超过 90°C 时，优先建议改善散热或放宽负压，不要继续加压超频。\n" +
        "4. BCLK 外频改动会影响内存/PCIe，风险高，除非用户明确要求，否则谨慎或避免建议。\n" +
        "5. 所有建议需在安全范围内，严禁建议超出 -50~+30 的 CO 值，严禁建议高于 95°C 的运行状态。\n" +
        "6. 用中文、简洁、分点回答，必要时给出下一步测试计划。";

    /// <summary>发送一次对话请求，返回助手回复文本。</summary>
    public static async Task<string> AskAsync(AiConfig cfg, string systemPrompt, string userContent, CancellationToken token)
    {
        using var http = new HttpClient();
        http.Timeout = TimeSpan.FromMinutes(3);

        if (!string.IsNullOrWhiteSpace(cfg.ApiKey))
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", cfg.ApiKey);

        var body = new
        {
            model = cfg.Model,
            messages = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userContent },
            },
            temperature = 0.3,
            stream = false,
        };

        string url = cfg.BaseUrl.TrimEnd('/') + "/chat/completions";
        var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var resp = await http.PostAsync(url, content, token);
        string json = await resp.Content.ReadAsStringAsync(token);

        if (!resp.IsSuccessStatusCode)
            return $"AI 调用失败（HTTP {(int)resp.StatusCode}）：\n{json}";

        try
        {
            using var doc = JsonDocument.Parse(json);
            var msg = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content");
            return msg.ValueKind == JsonValueKind.String ? msg.GetString() ?? "(空响应)" : msg.GetRawText();
        }
        catch (Exception ex)
        {
            return $"AI 响应解析失败：{ex.Message}\n原始：{json}";
        }
    }
}
