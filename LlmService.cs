using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenAI;
using OpenAI.Chat;

namespace ResumeTailor;

/// <summary>
/// Wraps the OpenAI-compatible Gemini API (Google AI Studio endpoint) to send
/// ATS-optimization prompts and return structured JSON patches.
/// Supports configurable model via GEMINI_MODEL env var, rate-limit retry with
/// exponential back-off, and automatic fallback to gemini-3.8-flash on quota errors.
/// </summary>
public class LlmService
{
    // ── Configuration ─────────────────────────────────────────────────────────

    private const string GeminiEndpoint    = "https://generativelanguage.googleapis.com/v1beta/openai/";
    private const string DefaultModel      = "gemini-3.5-flash-lite";
    private const string FallbackModel     = "gemini-3.8-flash";
    private const int    MaxRetries        = 5;
    private const int    BaseBackoffMs     = 2_000;

    private readonly string _apiKey;
    private string _modelName;

    public LlmService()
    {
        string? key = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new InvalidOperationException(
                "[FATAL] GEMINI_API_KEY environment variable is not set or is empty.\n" +
                "        1. Go to https://aistudio.google.com/app/apikey and create a free API key.\n" +
                "        2. Set the key:  $env:GEMINI_API_KEY = \"AIza...\"\n" +
                "        3. Re-run:       dotnet run");
        }
        _apiKey    = key;
        _modelName = Environment.GetEnvironmentVariable("GEMINI_MODEL") ?? DefaultModel;

        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine($"[GEMINI] Using model: {_modelName}  (override via GEMINI_MODEL env var)");
        Console.ResetColor();
    }

    // ── Build ChatClient ──────────────────────────────────────────────────────

    private ChatClient BuildClient(string? modelOverride = null)
    {
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri(GeminiEndpoint),
        };
        var credential = new ApiKeyCredential(_apiKey);
        var openAiClient = new OpenAIClient(credential, options);
        return openAiClient.GetChatClient(modelOverride ?? _modelName);
    }

    // ── Core low-level LLM call with retry + fallback ─────────────────────────

    /// <summary>
    /// Sends a system + user message pair to Gemini, requesting JSON object output.
    /// Retries on 429 with exponential back-off (honouring Retry-After when present).
    /// Falls back to <see cref="FallbackModel"/> on model-level quota exhaustion.
    /// </summary>
    private async Task<string> CallLlmAsync(string systemPrompt, string userContent, string? modelOverride = null)
    {
        if (string.IsNullOrWhiteSpace(userContent))
            return "{}";

        string effectiveModel = modelOverride ?? _modelName;

        for (int attempt = 0; attempt <= MaxRetries; attempt++)
        {
            try
            {
                var client  = BuildClient(effectiveModel);
                var messages = new List<ChatMessage>
                {
                    new SystemChatMessage(systemPrompt),
                    new UserChatMessage(userContent),
                };
                var chatOptions = new ChatCompletionOptions
                {
                    ResponseFormat = ChatResponseFormat.CreateJsonObjectFormat(),
                };

                ChatCompletion result = await client.CompleteChatAsync(messages, chatOptions);
                string text = result.Content.FirstOrDefault()?.Text ?? "{}";
                return StripCodeFences(text.Trim());
            }
            catch (ClientResultException ex) when (IsRateLimitError(ex))
            {
                // Check whether this is a model-quota error that warrants model fallback
                bool isModelQuota = ex.Message.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase)
                                 || ex.Message.Contains("rate_limit_exceeded", StringComparison.OrdinalIgnoreCase);

                if (isModelQuota && effectiveModel != FallbackModel && attempt == 0)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine($"[GEMINI] ⚠ Quota limit on '{effectiveModel}'. Switching to fallback model '{FallbackModel}'...");
                    Console.ResetColor();
                    effectiveModel = FallbackModel;
                    continue;
                }

                if (attempt == MaxRetries)
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine($"[GEMINI] ✗ Rate limit persists after {MaxRetries} retries. Giving up.");
                    Console.ResetColor();
                    throw;
                }

                int waitMs = GetRetryWaitMs(ex, attempt);
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"[GEMINI] ⏳ Rate limited (HTTP 429). Waiting {waitMs / 1000.0:F1}s before retry {attempt + 1}/{MaxRetries}...");
                Console.ResetColor();
                await Task.Delay(waitMs);
            }
        }

        return "{}";
    }

    private static bool IsRateLimitError(ClientResultException ex) =>
        ex.Status == (int)HttpStatusCode.TooManyRequests
     || ex.Message.Contains("429", StringComparison.OrdinalIgnoreCase)
     || ex.Message.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase);

    private static int GetRetryWaitMs(ClientResultException ex, int attempt)
    {
        // Try Retry-After header (seconds)
        if (ex.GetRawResponse() is { } raw)
        {
            if (raw.Headers.TryGetValue("Retry-After", out string? retryAfter)
                && int.TryParse(retryAfter, out int seconds))
            {
                return (seconds + 1) * 1_000;
            }
        }
        // Exponential backoff: 2s, 4s, 8s, 16s, 32s
        return BaseBackoffMs * (int)Math.Pow(2, attempt);
    }

    // ── PII Strip (never send contact info to cloud) ──────────────────────────

    /// <summary>
    /// Returns an anonymized copy of <paramref name="master"/> with all
    /// personal contact fields (Name, Email, Phone, LinkedIn, Location) cleared
    /// before the data is serialized into any LLM prompt.
    /// </summary>
    private static ResumeModel StripPii(ResumeModel master) =>
        master with
        {
            Name    = "[CANDIDATE]",
            Contact = new ContactInfo(Email: "", Phone: "", LinkedIn: "", Location: ""),
        };

    // ── System Prompts ────────────────────────────────────────────────────────

    private const string JsonSystemPrompt = """
        You are an expert ATS resume optimizer and JSON generator.

        YOUR TASK:
        Analyze the Target Job Description and Candidate Resume Data, then return a tailored JSON patch to maximize ATS alignment and keyword matching.

        STRICT REQUIREMENTS:
        1. Target Role & Professional Summary:
           - Identify and extract the EXACT Job Title / Role as stated in the Target Job Description (e.g. "Senior .NET Developer", "Full Stack Engineer", "Cloud Solutions Architect", "Software Developer").
           - Return this exact title in the "target_role" field. Do NOT invent, generalize, or change the role.
           - Generate 5 to 6 concise, tailored bullet points targeting this exact role, core requirements, and domain.
           - CRITICAL: The candidate has strictly "5+ years" of professional experience (started career in Jan 2020).
           - The VERY FIRST summary bullet point MUST start with the EXACT role from the Job Description followed by "with 5+ years of professional experience":
             "[Exact Role from Job Description] with 5+ years of professional experience..."
             (e.g., if JD is for "Senior .NET Developer", bullet 1 must start: "Senior .NET Developer with 5+ years of professional experience...").
           - Every resume summary MUST mention 5+ years of experience. NEVER omit the years of experience. NEVER write 6, 6+, 7, or higher.

        2. Experience Bullets — PRESERVE AND AUGMENT (DO NOT REPLACE):
           - For EVERY job in the experience section you are given the candidate's EXISTING bullet points.
           - YOU MUST KEEP EVERY EXISTING BULLET POINT. Do not remove, shorten, or paraphrase existing bullets.
           - If the existing bullets are already 5 or more, enrich them by weaving in JD keywords and technologies inline — do not remove any.
           - If there are fewer than 5 existing bullets, ADD brand-new achievement-oriented bullets (starting with a strong action verb, emphasizing measurable impact) that integrate keywords, tools, and technologies from the job description, until you reach exactly 5 to 6 bullets total.
           - Inject ALL relevant technologies, frameworks, programming languages, databases, cloud tools, and keywords found in the job description into the bullets.
           - Keep experience duration strictly aligned with "5+ years" of experience.

        3. Technical Skills — INJECT ALL JD KEYWORDS (MOST IMPORTANT):
           - Retain every skill already in the master resume — do NOT drop any existing skill.
           - BEFORE generating the response, you MUST read the entire Job Description line by line and extract EVERY SINGLE technical keyword.
           - This includes: programming languages, frameworks, libraries, databases, cloud services (AWS, Azure, GCP), DevOps tools, CI/CD tools, messaging systems, monitoring tools, testing frameworks, methodologies, architecture patterns, and ANY other technology or tool name mentioned.
           - Add each extracted keyword to the most appropriate skill category.
           - If you are unsure about the category, add it to "Additional Technologies".
           - ZERO TOLERANCE: Do not miss ANY technology or keyword mentioned in the JD. Every single one must appear in the skills output.

        4. Strict JSON Output:
           - Return ONLY the valid JSON object matching the requested schema.
           - Do not include markdown code fences (```), explanations, notes, or conversational text.
        """;

    // ── Section-aware system prompts (used for resume parsing) ────────────────

    private const string ParseHeaderSystemPrompt = """
        You are a resume parser. Extract ONLY the header info from the resume text.
        Return a JSON object with exactly these keys (use empty string if absent):
        { "Name": "", "Email": "", "Phone": "", "LinkedIn": "", "Location": "" }
        Return ONLY the JSON object. No markdown, no explanation.
        """;

    private const string ParseSummarySystemPrompt = """
        You are a resume parser. The text below is the SUMMARY/OBJECTIVE section of a resume.
        Extract ONLY the bullet points or sentences from this section as a JSON array of strings inside a JSON object.
        Do NOT include bullet symbols (•, -, *) in the strings.
        Return ONLY: {"items": ["bullet 1", "bullet 2", ...]}
        If there is nothing, return: {"items": []}
        """;

    private const string ParseSkillsSystemPrompt = """
        You are a resume parser. The text below is the TECHNICAL SKILLS / SKILLS section of a resume.
        Group the skills by category and return a JSON object:
        { "groups": [ { "Category": "Category Name", "Items": ["skill1", "skill2"] }, ... ] }
        Each item in Items should be a single skill or technology, split on commas if needed.
        Return ONLY the JSON object. No markdown, no explanation.
        """;

    private const string ParseExperienceSystemPrompt = """
        You are a resume parser. The text below is the PROFESSIONAL EXPERIENCE / WORK HISTORY section.
        Extract EVERY job entry and return a JSON object:
        {
          "jobs": [
            {
              "Title": "Job Title",
              "Company": "Company Name",
              "DateRange": "Mon YYYY – Mon YYYY or Present",
              "Location": "City, State or Remote",
              "Environment": "comma-separated tech stack if listed (empty string otherwise)",
              "Bullets": ["bullet point 1", "bullet point 2", ...]
            }
          ]
        }
        IMPORTANT:
        - Include ALL jobs — do not skip any.
        - Bullets are the achievement/responsibility lines under each job.
        - Strip leading bullet symbols (•, -, *) from Bullets strings.
        - If a field is missing, use an empty string.
        Return ONLY the JSON object. No markdown, no explanation.
        """;

    private const string ParseEducationSystemPrompt = """
        You are a resume parser. The text below is the EDUCATION section of a resume.
        Extract every degree/school and return a JSON object:
        { "education": [ { "Degree": "", "School": "", "DateRange": "", "Notes": "" } ] }
        Return ONLY the JSON object. No markdown, no explanation.
        """;

    private const string ParseProjectsSystemPrompt = """
        You are a resume parser. The text below is the PROJECTS section of a resume.
        Extract every project and return a JSON object:
        { "projects": [ { "Name": "", "Technologies": "", "Bullets": ["bullet 1", ...] } ] }
        Strip leading bullet symbols from Bullets. Return ONLY the JSON object.
        """;

    private const string ParseCertsSystemPrompt = """
        You are a resume parser. The text below contains certifications, honors, or awards.
        Return a JSON object with a flat array of strings: {"items": ["cert 1", "cert 2"]}
        Return ONLY the JSON object. No markdown, no explanation.
        """;

    // ── Main tailoring entry point (1 LLM call per job) ──────────────────────

    /// <summary>
    /// Tailors the resume for a job description in a single LLM call.
    /// PII is stripped before sending to Gemini; the renderer re-applies
    /// real contact info from master.json.
    /// </summary>
    public async Task<TailoredPatch?> TailorResumeAsync(string jobDescription, ResumeModel master)
    {
        string cleanedJd = CleanJobDescription(jobDescription);

        // Strip PII before serializing into the prompt
        ResumeModel anonymized = StripPii(master);

        // Build per-role context including ALL existing bullets
        var experienceContext = anonymized.Experience.Select(e => new
        {
            company          = e.Company,
            title            = e.Title,
            date_range       = e.DateRange,
            environment      = e.Environment,
            existing_bullets = e.Bullets,
        });

        var resumeSummary = new
        {
            experience_years = "5+ years",
            experience       = experienceContext,
            skills           = anonymized.Skills.Select(s => new { category = s.Category, items = s.Items }),
        };

        string resumeJson  = JsonSerializer.Serialize(resumeSummary, new JsonSerializerOptions { WriteIndented = false });
        string companyList = string.Join("\n", master.Experience.Select(e => $"- \"{e.Company}\""));

        string prompt =
            $$"""
            === TARGET JOB DESCRIPTION ===
            {{cleanedJd}}

            === CANDIDATE RESUME PROFILE (existing bullets included for every role) ===
            {{resumeJson}}

            TASK:
            Tailor the candidate's resume for the target job description to achieve a maximum ATS match score.

            BEFORE GENERATING YOUR RESPONSE, complete this internal checklist:
            - Read the ENTIRE job description top to bottom.
            - Extract EVERY technology, tool, framework, language, service, platform, methodology, and keyword mentioned.
            - Verify that EACH extracted keyword appears somewhere in your JSON output (in summary bullets, experience bullets, OR skills).
            - If a keyword is missing, add it to the appropriate skills category.

            Return a single JSON object with these exact keys:

            1. "target_role": The EXACT job title / role as advertised in the Target Job Description (e.g. "Senior .NET Developer", "Full Stack Engineer", "Cloud Solutions Architect", "Software Developer"). Do not alter or generalize it.

            2. "summary": Exactly 5 to 6 concise, achievement-oriented ATS bullet points tailored directly to this job description.
               MANDATORY RULE FOR BULLET 1: The very first bullet point MUST begin with the EXACT role from the Job Description followed by "with 5+ years of professional experience":
               "<Exact Role from Job Description> with 5+ years of professional experience..."
               (Example: If the job description is for a "Senior .NET Developer", bullet 1 MUST begin: "Senior .NET Developer with 5+ years of professional experience..."). NEVER write 6, 6+, or 7 years.

            3. "experience": An array containing an entry for EACH of the candidate's companies listed below:
               {{companyList}}
               CRITICAL RULES FOR EXPERIENCE BULLETS:
               - Each role's existing_bullets are provided above. YOU MUST KEEP EVERY EXISTING BULLET in the output.
               - Do NOT remove, shorten, or paraphrase any existing bullet point.
               - If a role already has 5+ bullets, enrich them by weaving in JD keywords/technologies inline, then output all of them.
               - If a role has fewer than 5 bullets, ADD new achievement-oriented bullet points (strong action verb + measurable impact + JD keywords) until you reach exactly 5–6 total.
               - Inject ALL technologies, frameworks, languages, databases, cloud tools, and keywords from the JD into the bullets.
               Output format:
               [
                 { "company": "<Exact Company Name>", "bullets": ["existing bullet 1 (possibly enriched)", "existing bullet 2", ..., "new bullet if needed"] }
               ]

            4. "skills": This is the MOST CRITICAL section for ATS scoring.
               - Start with ALL skills already in the candidate's profile (do NOT drop any).
               - Then extract EVERY SINGLE technical keyword from the JD and add it.
               - Categories should include but are not limited to: Programming Languages, Frameworks & Libraries, Databases, Cloud Platforms, DevOps & Tools, Testing & Quality, Monitoring & Observability, Architecture & Design, Methodologies, Security & Authentication, Messaging & Distributed Systems.
               - ZERO TOLERANCE for missing JD keywords. Every technology mentioned in the JD MUST appear here.
               Output format:
               [
                 { "category": "Programming Languages", "items": ["C#", "Python", ...] }
               ]

            CRITICAL FORMATTING INSTRUCTIONS:
            - Return ONLY a valid JSON object starting with { and ending with }.
            - Every property name and string value must use double quotes.
            - Ensure every element and property is separated by a comma.
            - Do not include markdown code fences (no ```), explanations, or conversational filler.
            """;

        string raw = await CallLlmAsync(JsonSystemPrompt, prompt);
        return ParsePatch(raw, master, cleanedJd);
    }

    // ── Resume parsing (PDF → master.json) ───────────────────────────────────

    /// <summary>
    /// Parses raw resume text into a <see cref="ResumeModel"/> using a section-aware,
    /// multi-call strategy. The raw text is first split into named sections by C# regex,
    /// then each section is sent to the Gemini API — avoiding context-window overflow.
    /// </summary>
    public async Task<ResumeModel?> ParseResumeAsync(string rawResumeText)
    {
        var sections = SplitIntoSections(rawResumeText);
        PrintSectionMap(sections);

        // Parse header (name + contact) — this is NOT anonymized since it's seeding master.json locally
        string headerText = sections.TryGetValue("HEADER", out var h) ? h : rawResumeText[..Math.Min(300, rawResumeText.Length)];
        var headerJson    = await CallLlmRawAsync(ParseHeaderSystemPrompt, headerText);
        var (name, contact) = ParseHeader(headerJson, headerText);

        var summary = await ParseSectionAsync(
            ParseSummarySystemPrompt,
            sections.GetValueOrDefault("SUMMARY", ""),
            "summary",
            json => ParseWrappedStringArray(json, "items"));
        if (summary.Count == 0 && sections.TryGetValue("SUMMARY", out var sText))
            summary = FallbackParseSummary(sText);

        var skills = await ParseSectionAsync(
            ParseSkillsSystemPrompt,
            sections.GetValueOrDefault("SKILLS", ""),
            "skills",
            json => ParseWrappedSkillGroups(json, "groups"));
        if (skills.Count == 0 && sections.TryGetValue("SKILLS", out var skText))
            skills = FallbackParseSkills(skText);

        var experience = await ParseSectionAsync(
            ParseExperienceSystemPrompt,
            sections.GetValueOrDefault("EXPERIENCE", ""),
            "experience",
            json => ParseWrappedExperience(json, "jobs"));
        if (experience.Count == 0 && sections.TryGetValue("EXPERIENCE", out var expText))
            experience = FallbackParseExperience(expText);

        var education = await ParseSectionAsync(
            ParseEducationSystemPrompt,
            sections.GetValueOrDefault("EDUCATION", ""),
            "education",
            json => ParseWrappedEducation(json, "education"));
        if (education.Count == 0 && sections.TryGetValue("EDUCATION", out var eduText))
            education = FallbackParseEducation(eduText);

        var projects = await ParseSectionAsync(
            ParseProjectsSystemPrompt,
            sections.GetValueOrDefault("PROJECTS", ""),
            "projects",
            json => ParseWrappedProjects(json, "projects"));
        if (projects.Count == 0 && sections.TryGetValue("PROJECTS", out var prText))
            projects = FallbackParseProjects(prText);

        var certs = await ParseSectionAsync(
            ParseCertsSystemPrompt,
            sections.GetValueOrDefault("CERTIFICATIONS", ""),
            "certs",
            json => ParseWrappedStringArray(json, "items"));
        if (certs.Count == 0 && sections.TryGetValue("CERTIFICATIONS", out var cText))
            certs = FallbackParseList(cText);

        return new ResumeModel(
            Name:           name,
            Contact:        contact,
            Summary:        summary,
            Experience:     experience,
            Education:      education,
            Skills:         skills,
            Projects:       projects,
            Certifications: certs,
            Honors:         []);
    }

    /// <summary>
    /// Like CallLlmAsync but does NOT force JSON object format — used for
    /// header parsing where the response may be a plain object without strict schema.
    /// </summary>
    private async Task<string> CallLlmRawAsync(string systemPrompt, string userContent)
    {
        if (string.IsNullOrWhiteSpace(userContent)) return "{}";
        try
        {
            var client  = BuildClient();
            var messages = new List<ChatMessage>
            {
                new SystemChatMessage(systemPrompt),
                new UserChatMessage(userContent),
            };
            // No ResponseFormat — header prompts may not return strict JSON objects
            ChatCompletion result = await client.CompleteChatAsync(messages);
            return StripCodeFences(result.Content.FirstOrDefault()?.Text?.Trim() ?? "{}");
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"[GEMINI] ⚠ Header parse error: {ex.Message}");
            Console.ResetColor();
            return "{}";
        }
    }

    private async Task<T> ParseSectionAsync<T>(
        string systemPrompt,
        string sectionText,
        string sectionName,
        Func<string, T> parser)
        where T : new()
    {
        if (string.IsNullOrWhiteSpace(sectionText))
        {
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.WriteLine($"[PARSE] {sectionName}: section not found, skipping.");
            Console.ResetColor();
            return new T();
        }

        string raw = await CallLlmAsync(systemPrompt, sectionText);
        try
        {
            T result = parser(raw);
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.WriteLine($"[PARSE] {sectionName}: parsed OK.");
            Console.ResetColor();
            return result;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"[PARSE] ⚠ {sectionName} parse error: {ex.Message}");
            Console.ResetColor();
            return new T();
        }
    }

    // ── Section splitting ─────────────────────────────────────────────────────

    /// <summary>
    /// Splits raw resume text into named sections based on common resume section header patterns.
    /// </summary>
    public static Dictionary<string, string> SplitIntoSections(string text)
    {
        var sectionPatterns = new (string Key, string Pattern)[]
        {
            ("SUMMARY",        @"\b(SUMMARY|PROFESSIONAL\s+SUMMARY|OBJECTIVE|CAREER\s+OBJECTIVE|PROFILE|ABOUT\s+ME|EXECUTIVE\s+SUMMARY)\b"),
            ("SKILLS",         @"\b(TECHNICAL\s+SKILLS|SKILLS|CORE\s+COMPETENCIES|TECHNOLOGIES|KEY\s+SKILLS|EXPERTISE|TECHNICAL\s+EXPERTISE|AREAS\s+OF\s+EXPERTISE)\b"),
            ("EXPERIENCE",     @"\b(PROFESSIONAL\s+EXPERIENCE|WORK\s+EXPERIENCE|EXPERIENCE|EMPLOYMENT\s+HISTORY|WORK\s+HISTORY|PROFESSIONAL\s+BACKGROUND|RELEVANT\s+EXPERIENCE)\b"),
            ("EDUCATION",      @"\b(EDUCATION|ACADEMIC\s+BACKGROUND|EDUCATIONAL\s+BACKGROUND|QUALIFICATIONS)\b"),
            ("PROJECTS",       @"\b(PROJECTS|ACADEMIC\s+PROJECTS|PERSONAL\s+PROJECTS|SIDE\s+PROJECTS|KEY\s+PROJECTS|NOTABLE\s+PROJECTS|TECHNICAL\s+PROJECTS)\b"),
            ("CERTIFICATIONS", @"\b(CERTIFICATIONS|CERTIFICATES|LICENSES|HONORS|AWARDS|ACHIEVEMENTS|ACCOMPLISHMENTS)\b"),
        };

        var lines   = text.Split('\n');
        var result  = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string?     currentKey = "HEADER";
        var         currentLines = new List<string>();

        foreach (var line in lines)
        {
            string trimmed  = line.Trim();
            string candidate = Regex.Replace(trimmed, @"^[\s•\-\*#_~]+|[\s:\-\—\–_#~]+$", "").Trim();
            string? matched = null;

            if (candidate.Length > 0 && candidate.Length < 60)
            {
                foreach (var (key, pattern) in sectionPatterns)
                {
                    if (Regex.IsMatch(candidate, $"^{pattern}$", RegexOptions.IgnoreCase))
                    {
                        matched = key;
                        break;
                    }
                }
            }

            if (matched is not null)
            {
                if (currentKey is not null)
                    result[currentKey] = string.Join("\n", currentLines).Trim();

                currentKey   = matched;
                currentLines = [];
            }
            else
            {
                currentLines.Add(line);
            }
        }

        if (currentKey is not null)
            result[currentKey] = string.Join("\n", currentLines).Trim();

        // Promote unlabelled summary paragraphs out of HEADER section
        if (!result.ContainsKey("SUMMARY") || string.IsNullOrWhiteSpace(result["SUMMARY"]))
        {
            if (result.TryGetValue("HEADER", out var headerText) && !string.IsNullOrWhiteSpace(headerText))
            {
                var hLines = headerText.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
                var contactLines = new List<string>();
                var summaryLines = new List<string>();

                foreach (var hl in hLines)
                {
                    bool isContact = hl.Contains('@') ||
                                     Regex.IsMatch(hl, @"\+?\d[\d\s\-\(\)]{7,}") ||
                                     hl.Contains("linkedin.com", StringComparison.OrdinalIgnoreCase) ||
                                     hl.Contains("github.com",   StringComparison.OrdinalIgnoreCase) ||
                                     hl.Contains("http://",      StringComparison.OrdinalIgnoreCase) ||
                                     hl.Contains("https://",     StringComparison.OrdinalIgnoreCase);

                    bool isHeaderTitle = !isContact && summaryLines.Count == 0 && hl.Split(' ').Length <= 4 &&
                                         !Regex.IsMatch(hl, @"\b(?:years|experience|building|skilled|engineer\s+with|developer\s+with)\b", RegexOptions.IgnoreCase);

                    if (isContact || isHeaderTitle)
                        contactLines.Add(hl);
                    else
                        summaryLines.Add(hl);
                }

                if (summaryLines.Count > 0)
                {
                    result["HEADER"]  = string.Join("\n", contactLines).Trim();
                    result["SUMMARY"] = string.Join("\n", summaryLines).Trim();
                }
            }
        }

        return result;
    }

    private static void PrintSectionMap(Dictionary<string, string> sections)
    {
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine("[PARSE] Detected sections: " +
            string.Join(", ", sections.Keys.Select(k => $"{k}({sections[k].Length}ch)")));
        Console.ResetColor();
    }

    // ── JSON Helpers for the resume-parser responses ──────────────────────────

    private static string GetProp(JsonElement el, params string[] names)
    {
        foreach (var name in names)
            if (el.TryGetProperty(name, out var val)) return val.GetString() ?? "";
        foreach (var prop in el.EnumerateObject())
            if (names.Any(n => n.Equals(prop.Name, StringComparison.OrdinalIgnoreCase)))
                return prop.Value.GetString() ?? "";
        return "";
    }

    private static List<string> GetStringArray(JsonElement el, params string[] names)
    {
        foreach (var name in names)
        {
            if (el.TryGetProperty(name, out var val) && val.ValueKind == JsonValueKind.Array)
                return val.EnumerateArray()
                    .Select(x => x.GetString()?.Trim().TrimStart('•', '-', '*', ' ') ?? "")
                    .Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        }
        foreach (var prop in el.EnumerateObject())
        {
            if (names.Any(n => n.Equals(prop.Name, StringComparison.OrdinalIgnoreCase)) && prop.Value.ValueKind == JsonValueKind.Array)
                return prop.Value.EnumerateArray()
                    .Select(x => x.GetString()?.Trim().TrimStart('•', '-', '*', ' ') ?? "")
                    .Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        }
        return [];
    }

    private static (string Name, ContactInfo Contact) ParseHeader(string json, string rawHeaderText)
    {
        string name = "", email = "", phone = "", linkedin = "", location = "";
        try
        {
            int s = json.IndexOf('{'), e = json.LastIndexOf('}');
            if (s >= 0 && e >= s)
            {
                using var doc = JsonDocument.Parse(json[s..(e + 1)]);
                var root = doc.RootElement;
                name     = GetProp(root, "Name", "name", "full_name");
                email    = GetProp(root, "Email", "email");
                phone    = GetProp(root, "Phone", "phone", "phone_number");
                linkedin = GetProp(root, "LinkedIn", "linkedin", "linkedin_url");
                location = GetProp(root, "Location", "location", "address", "city");
            }
        }
        catch { }

        // Deterministic fallbacks from raw header text
        if (string.IsNullOrWhiteSpace(name))
        {
            var firstLine = rawHeaderText.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
            if (!firstLine.Contains('@') && firstLine.Length < 40)
                name = firstLine;
        }
        if (string.IsNullOrWhiteSpace(email))
        {
            var m = Regex.Match(rawHeaderText, @"[\w\.\-]+@[\w\-]+\.[\w]+");
            if (m.Success) email = m.Value;
        }
        if (string.IsNullOrWhiteSpace(phone))
        {
            var m = Regex.Match(rawHeaderText, @"\+?\d[\d\s\-\(\)]{7,}\d");
            if (m.Success) phone = m.Value;
        }
        if (string.IsNullOrWhiteSpace(linkedin))
        {
            var m = Regex.Match(rawHeaderText, @"https?://(?:www\.)?linkedin\.com/in/[\w\-]+", RegexOptions.IgnoreCase);
            if (m.Success) linkedin = m.Value;
        }

        return (name, new ContactInfo(email, phone, linkedin, location));
    }

    // ── Wrapped-JSON parsers (Gemini JSON-object mode wraps arrays in objects) ─

    private static List<string> ParseWrappedStringArray(string json, string key)
    {
        try
        {
            // Try wrapped: { "items": [...] }
            int os = json.IndexOf('{'), oe = json.LastIndexOf('}');
            if (os >= 0 && oe > os)
            {
                using var doc = JsonDocument.Parse(json[os..(oe + 1)]);
                var root = doc.RootElement;
                // Try the named key, or fall back to first array property
                if (root.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
                    return ExtractStringList(arr);
                foreach (var prop in root.EnumerateObject())
                    if (prop.Value.ValueKind == JsonValueKind.Array)
                        return ExtractStringList(prop.Value);
            }
            // Fall back to bare array
            int s = json.IndexOf('['), e = json.LastIndexOf(']');
            if (s >= 0 && e > s)
            {
                using var doc = JsonDocument.Parse(json[s..(e + 1)]);
                return ExtractStringList(doc.RootElement);
            }
        }
        catch { }
        return [];
    }

    private static List<string> ExtractStringList(JsonElement arr) =>
        arr.EnumerateArray()
           .Select(el => el.GetString()?.Trim().TrimStart('•', '-', '*', ' ') ?? "")
           .Where(x => !string.IsNullOrWhiteSpace(x))
           .ToList();

    private static List<SkillGroup> ParseWrappedSkillGroups(string json, string key)
    {
        try
        {
            int os = json.IndexOf('{'), oe = json.LastIndexOf('}');
            if (os >= 0 && oe > os)
            {
                using var doc = JsonDocument.Parse(json[os..(oe + 1)]);
                var root = doc.RootElement;
                if (root.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
                    return ParseSkillGroupsFromArray(arr);
                foreach (var prop in root.EnumerateObject())
                    if (prop.Value.ValueKind == JsonValueKind.Array)
                        return ParseSkillGroupsFromArray(prop.Value);
            }
            // Bare array fallback
            int s = json.IndexOf('['), e = json.LastIndexOf(']');
            if (s >= 0 && e > s)
            {
                using var doc = JsonDocument.Parse(json[s..(e + 1)]);
                return ParseSkillGroupsFromArray(doc.RootElement);
            }
        }
        catch { }
        return [];
    }

    private static List<SkillGroup> ParseSkillGroupsFromArray(JsonElement arr)
    {
        var groups = new List<SkillGroup>();
        foreach (var el in arr.EnumerateArray())
        {
            string cat = GetProp(el, "Category", "category", "name", "group");
            var items  = GetStringArray(el, "Items", "items", "skills", "values");
            if (!string.IsNullOrWhiteSpace(cat) && items.Count > 0)
                groups.Add(new SkillGroup(cat, items));
        }
        return groups;
    }

    private static List<ExperienceEntry> ParseWrappedExperience(string json, string key)
    {
        try
        {
            json = SanitizeJson(json);
            int os = json.IndexOf('{'), oe = json.LastIndexOf('}');
            if (os >= 0 && oe > os)
            {
                using var doc = JsonDocument.Parse(json[os..(oe + 1)]);
                var root = doc.RootElement;
                if (root.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
                    return ParseExperienceFromArray(arr);
                foreach (var prop in root.EnumerateObject())
                    if (prop.Value.ValueKind == JsonValueKind.Array)
                        return ParseExperienceFromArray(prop.Value);
            }
            // Bare array fallback
            int s = json.IndexOf('['), e = json.LastIndexOf(']');
            if (s >= 0 && e > s)
            {
                using var doc = JsonDocument.Parse(json[s..(e + 1)]);
                return ParseExperienceFromArray(doc.RootElement);
            }
        }
        catch { }
        return [];
    }

    private static List<ExperienceEntry> ParseExperienceFromArray(JsonElement arr)
    {
        var list = new List<ExperienceEntry>();
        foreach (var el in arr.EnumerateArray())
        {
            string title   = GetProp(el, "Title", "title", "job_title", "role");
            string company = GetProp(el, "Company", "company", "company_name", "employer");
            string date    = GetProp(el, "DateRange", "dateRange", "dates", "date", "period");
            string loc     = GetProp(el, "Location", "location", "city");
            string env     = GetProp(el, "Environment", "environment", "tech_stack");
            var bullets    = GetStringArray(el, "Bullets", "bullets", "bullet_points", "responsibilities", "points");
            if (!string.IsNullOrWhiteSpace(company) || !string.IsNullOrWhiteSpace(title))
                list.Add(new ExperienceEntry(title, company, date, loc, env, bullets));
        }
        return list;
    }

    private static List<EducationEntry> ParseWrappedEducation(string json, string key)
    {
        try
        {
            int os = json.IndexOf('{'), oe = json.LastIndexOf('}');
            if (os >= 0 && oe > os)
            {
                using var doc = JsonDocument.Parse(json[os..(oe + 1)]);
                var root = doc.RootElement;
                if (root.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
                    return ParseEducationFromArray(arr);
                foreach (var prop in root.EnumerateObject())
                    if (prop.Value.ValueKind == JsonValueKind.Array)
                        return ParseEducationFromArray(prop.Value);
            }
            int s = json.IndexOf('['), e = json.LastIndexOf(']');
            if (s >= 0 && e > s)
            {
                using var doc = JsonDocument.Parse(json[s..(e + 1)]);
                return ParseEducationFromArray(doc.RootElement);
            }
        }
        catch { }
        return [];
    }

    private static List<EducationEntry> ParseEducationFromArray(JsonElement arr) =>
        arr.EnumerateArray().Select(el => new EducationEntry(
            GetProp(el, "Degree", "degree", "qualification"),
            GetProp(el, "School", "school", "university", "institution", "college"),
            GetProp(el, "DateRange", "dateRange", "dates", "date", "year", "period"),
            GetProp(el, "Notes", "notes", "gpa")
        )).ToList();

    private static List<ProjectEntry> ParseWrappedProjects(string json, string key)
    {
        try
        {
            int os = json.IndexOf('{'), oe = json.LastIndexOf('}');
            if (os >= 0 && oe > os)
            {
                using var doc = JsonDocument.Parse(json[os..(oe + 1)]);
                var root = doc.RootElement;
                if (root.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
                    return ParseProjectsFromArray(arr);
                foreach (var prop in root.EnumerateObject())
                    if (prop.Value.ValueKind == JsonValueKind.Array)
                        return ParseProjectsFromArray(prop.Value);
            }
            int s = json.IndexOf('['), e = json.LastIndexOf(']');
            if (s >= 0 && e > s)
            {
                using var doc = JsonDocument.Parse(json[s..(e + 1)]);
                return ParseProjectsFromArray(doc.RootElement);
            }
        }
        catch { }
        return [];
    }

    private static List<ProjectEntry> ParseProjectsFromArray(JsonElement arr)
    {
        var list = new List<ProjectEntry>();
        foreach (var el in arr.EnumerateArray())
        {
            string name    = GetProp(el, "Name", "name", "title", "project_name");
            string tech    = GetProp(el, "Technologies", "technologies", "tech_stack", "tools");
            var bullets    = GetStringArray(el, "Bullets", "bullets", "bullet_points", "points");
            if (!string.IsNullOrWhiteSpace(name))
                list.Add(new ProjectEntry(name, tech, bullets));
        }
        return list;
    }

    // ── Deterministic C# Fallback Parsers ─────────────────────────────────────

    public static List<string> FallbackParseSummary(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var bullets = new List<string>();
        var lines = text.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines)
        {
            var trimmed = line.Trim().TrimStart('•', '-', '*', ' ').Trim();
            if (string.IsNullOrWhiteSpace(trimmed)) continue;
            if (trimmed.Length > 120 && !line.TrimStart().StartsWith("•") && !line.TrimStart().StartsWith("-"))
            {
                var sentences = Regex.Split(trimmed, @"(?<=[.!?])\s+(?=[A-Z])");
                foreach (var s in sentences)
                    if (!string.IsNullOrWhiteSpace(s)) bullets.Add(s.Trim());
            }
            else
            {
                bullets.Add(trimmed);
            }
        }
        return bullets;
    }

    public static List<SkillGroup> FallbackParseSkills(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var list  = new List<SkillGroup>();
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines)
        {
            var trimmed = line.Trim().TrimStart('•', '-', '*', ' ').Trim();
            if (string.IsNullOrWhiteSpace(trimmed)) continue;
            int colon = trimmed.IndexOf(':');
            if (colon > 0)
            {
                string cat  = trimmed[..colon].Trim();
                string rest = trimmed[(colon + 1)..].Trim().TrimEnd('.');
                var items = rest.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Trim()).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
                if (!string.IsNullOrWhiteSpace(cat) && items.Count > 0)
                    list.Add(new SkillGroup(cat, items));
            }
        }
        return list;
    }

    public static List<string> FallbackParseList(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim().TrimStart('•', '-', '*', ' ').Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l) && !Regex.IsMatch(l, @"^certifications?:?$", RegexOptions.IgnoreCase))
            .ToList();
    }

    public static List<EducationEntry> FallbackParseEducation(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var list  = new List<EducationEntry>();
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();

        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i];
            if (Regex.IsMatch(line, @"\b(Master|Bachelor|Ph\.?D|B\.?S|M\.?S|Associate|Diploma)\b", RegexOptions.IgnoreCase))
            {
                string dateMatch = "";
                var dm = Regex.Match(line, @"\b(?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec|\d{4})\b.*", RegexOptions.IgnoreCase);
                string degree = line;
                if (dm.Success)
                {
                    dateMatch = dm.Value.Trim();
                    degree    = line[..dm.Index].Trim().TrimEnd('–', '-', '|', ',');
                }
                string school = (i + 1 < lines.Count) ? lines[++i] : "";
                list.Add(new EducationEntry(degree, school, dateMatch, ""));
            }
        }
        return list;
    }

    public static List<ProjectEntry> FallbackParseProjects(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var list = new List<ProjectEntry>();
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        ProjectEntry? current = null;
        var currentBullets = new List<string>();

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.StartsWith("•") || line.StartsWith("-") || line.StartsWith("*"))
            {
                currentBullets.Add(line.TrimStart('•', '-', '*', ' ').Trim());
            }
            else if (!string.IsNullOrWhiteSpace(line))
            {
                if (current is not null)
                {
                    list.Add(current with { Bullets = new List<string>(currentBullets) });
                    currentBullets.Clear();
                }
                current = new ProjectEntry(line, "", []);
            }
        }
        if (current is not null)
            list.Add(current with { Bullets = currentBullets });
        return list;
    }

    public static string SanitizeJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return raw;
        string clean = raw.Replace('\u201C', '"')
                          .Replace('\u201D', '"')
                          .Replace('\u2018', '\'')
                          .Replace('\u2019', '\'');
        clean = Regex.Replace(clean, @"(?<=[""}\]]|\btrue\b|\bfalse\b|\bnull\b|\d)\s*\n\s*(?=[""{[\[])", ",\n");
        clean = Regex.Replace(clean, @"(?<=""[\w_]+""),\s*(?=[{\[d""])", ": ");
        clean = Regex.Replace(clean, @",\s*([}\]])", "$1");
        return clean;
    }

    public static List<ExperienceEntry> FallbackParseExperience(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var list  = new List<ExperienceEntry>();
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();

        var datePattern = new Regex(@"\b(?:Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|Jun(?:e)?|Jul(?:y)?|Aug(?:ust)?|Sep(?:tember)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?|\d{4})\b\s*[\-–—\s]+\s*(?:Present|\d{4}|(?:Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|Jun(?:e)?|Jul(?:y)?|Aug(?:ust)?|Sep(?:tember)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?)\s+\d{4})", RegexOptions.IgnoreCase);

        string currentTitle = "", currentCompany = "", currentDate = "", currentLocation = "", currentEnv = "";
        var currentBullets = new List<string>();

        void SaveCurrentRole()
        {
            if (!string.IsNullOrWhiteSpace(currentCompany) || !string.IsNullOrWhiteSpace(currentTitle))
            {
                list.Add(new ExperienceEntry(currentTitle, currentCompany, currentDate, currentLocation, currentEnv, new List<string>(currentBullets)));
                currentBullets.Clear();
                currentTitle = currentCompany = currentDate = currentLocation = currentEnv = "";
            }
        }

        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i];

            if (line.StartsWith("•") || line.StartsWith("-") || line.StartsWith("*"))
            {
                currentBullets.Add(line.TrimStart('•', '-', '*', ' ').Trim());
                continue;
            }
            if (line.StartsWith("Environment:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Environment :", StringComparison.OrdinalIgnoreCase))
            {
                currentEnv = line[(line.IndexOf(':') + 1)..].Trim();
                continue;
            }

            var dateMatch = datePattern.Match(line);
            if (dateMatch.Success)
            {
                SaveCurrentRole();
                currentDate = dateMatch.Value.Trim();
                string nonDate = line.Remove(dateMatch.Index, dateMatch.Length).Trim().TrimEnd(',', '-', '–', '|');

                if (nonDate.Contains('|'))
                {
                    var parts = nonDate.Split('|');
                    currentTitle   = parts[0].Trim();
                    currentCompany = parts[1].Trim();
                }
                else
                {
                    if (nonDate.Contains(','))
                    {
                        var lastComma = nonDate.LastIndexOf(',');
                        currentCompany  = nonDate[..lastComma].Trim();
                        currentLocation = nonDate[(lastComma + 1)..].Trim();
                    }
                    else
                    {
                        currentCompany = nonDate;
                    }
                    if (i + 1 < lines.Count && !lines[i + 1].StartsWith("•") && !lines[i + 1].StartsWith("-") && !datePattern.IsMatch(lines[i + 1]))
                        currentTitle = lines[++i].Trim();
                }
            }
            else if (currentBullets.Count == 0 && string.IsNullOrWhiteSpace(currentTitle) && !line.StartsWith("Client:", StringComparison.OrdinalIgnoreCase))
            {
                currentTitle = line;
            }
            else if (currentBullets.Count > 0 && !line.StartsWith("•") && !line.StartsWith("-"))
            {
                currentBullets[^1] += " " + line;
            }
        }

        SaveCurrentRole();
        return list;
    }

    // ── TailoredPatch helpers ──────────────────────────────────────────────────

    public static string EnforceFivePlusYears(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        text = Regex.Replace(text, @"\b(?:over\s+)?([6-9]|\d{2})\+?\s+years\s+of\b", "5+ years of", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\b(?:over\s+)?([6-9]|\d{2})\+?\s+years\b", "5+ years", RegexOptions.IgnoreCase);
        return text;
    }

    public static List<string> EnsureSummaryHasFiveYears(List<string> bullets) =>
        EnsureSummaryHasRoleAndFiveYears(bullets, "");

    public static List<string> EnsureSummaryHasRoleAndFiveYears(List<string> bullets, string targetRole = "")
    {
        if (bullets == null || bullets.Count == 0) return bullets ?? [];

        var list = bullets.Select(EnforceFivePlusYears).ToList();
        targetRole = CleanTitle(targetRole);
        string first = list[0].Trim();

        if (string.IsNullOrWhiteSpace(targetRole))
        {
            if (list.Any(b => Regex.IsMatch(b, @"\b5\+?\s+years\b", RegexOptions.IgnoreCase)))
                return list;

            var titleMatch = Regex.Match(first, @"^(?<title>(?:Senior\s+|Lead\s+|Staff\s+|Principal\s+|Full[- ]Stack\s+|Backend\s+|Frontend\s+|Cloud\s+|AI\s+)*(?:Software\s+Engineer|Software\s+Developer|Full[- ]Stack\s+Developer|Backend\s+Developer|Frontend\s+Developer|System\s+Engineer|Solutions\s+Architect|Architect|Engineer|Developer|Specialist|Professional))\b(?<rest>.*)$", RegexOptions.IgnoreCase);
            if (titleMatch.Success)
            {
                string title = titleMatch.Groups["title"].Value.Trim();
                string rest  = CleanRestExperience(titleMatch.Groups["rest"].Value.Trim());
                list[0] = $"{title} with 5+ years of professional experience{rest}";
            }
            else
            {
                list[0] = $"Software Engineer with 5+ years of professional experience{CleanRestExperience(first)}";
            }
            return list;
        }

        var titlePrefixRegex = new Regex(
            @"^(?:A\s+|An\s+|The\s+)?(?<role>(?:(?:Senior|Lead|Staff|Principal|Associate|Junior|Chief)?\s*(?:Full[- ]Stack|Backend|Frontend|Cloud|DevOps|Platform|Data|AI|Machine\s+Learning|\.NET|Java|Python|C#|Software|Application|Systems?|Enterprise|Solutions?)?\s*(?:Software\s+)?(?:Engineer|Developer|Architect|Specialist|Consultant|Professional|Programmer|Analyst)))\b(?<rest>.*)$",
            RegexOptions.IgnoreCase);

        var match = titlePrefixRegex.Match(first);
        if (match.Success)
        {
            string rest = CleanRestExperience(match.Groups["rest"].Value.Trim());
            list[0] = $"{targetRole} with 5+ years of professional experience{rest}";
        }
        else if (Regex.IsMatch(first, @"^(?:with\s+)?5\+?\s+years\b", RegexOptions.IgnoreCase))
        {
            string rest = Regex.Replace(first, @"^(?:with\s+)?5\+?\s+years\s+(?:of\s+)?(?:professional\s+)?experience\s*,?\s*", "", RegexOptions.IgnoreCase).Trim();
            list[0] = $"{targetRole} with 5+ years of professional experience{CleanRestExperience(rest)}";
        }
        else if (Regex.IsMatch(first, @"^[A-Z][a-z]+ing\b"))
        {
            list[0] = $"{targetRole} with 5+ years of professional experience {char.ToLower(first[0])}{first[1..]}";
        }
        else
        {
            list[0] = $"{targetRole} with 5+ years of professional experience{CleanRestExperience(first)}";
        }

        return list;
    }

    private static string CleanRestExperience(string rest)
    {
        if (string.IsNullOrWhiteSpace(rest)) return ".";
        rest = Regex.Replace(rest, @"^,?\s*with\s+5\+?\s+years\s+(?:of\s+)?(?:professional\s+)?experience\s*,?\s*", "", RegexOptions.IgnoreCase).Trim();
        rest = Regex.Replace(rest, @"^,?\s*with\s+(?:extensive|proven|strong|deep|hands-on)?\s*(?:professional\s+)?experience\s*,?\s*", "", RegexOptions.IgnoreCase).Trim();
        if (Regex.IsMatch(rest, @"^(?:in|specializing|with|offering|focusing|bringing|driving|leading|building)\b", RegexOptions.IgnoreCase))
            return " " + rest;
        if (rest.StartsWith(",")) return rest;
        if (rest.StartsWith(".") || rest.StartsWith("!")) return rest;
        return ", " + rest.TrimStart(',', ' ');
    }

    /// <summary>
    /// Deterministically extracts the job title or target role from the job description text.
    /// </summary>
    public static string ExtractJobTitleFromJd(string jd)
    {
        if (string.IsNullOrWhiteSpace(jd)) return "";

        var labelMatch = Regex.Match(jd, @"(?:Job\s+Title|Position\s+Title|Title|Position|Role)\s*[:\-–|]\s*([A-Za-z0-9\s\.\+#\-/]{3,60})(?:\r|\n|$)", RegexOptions.IgnoreCase);
        if (labelMatch.Success)
        {
            string t = CleanTitle(labelMatch.Groups[1].Value);
            if (IsValidTitle(t)) return t;
        }

        var seekingMatch = Regex.Match(jd, @"(?:seeking|looking\s+for|hiring|recruiting)\s+(?:an?|our\s+next)\s+([A-Za-z0-9\s\.\+#\-/]{4,50}?)\s+(?:to|who|for|in|with)\b", RegexOptions.IgnoreCase);
        if (seekingMatch.Success)
        {
            string t = CleanTitle(seekingMatch.Groups[1].Value);
            if (IsValidTitle(t)) return t;
        }

        var lines = jd.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                      .Select(l => l.Trim())
                      .Where(l => l.Length > 0)
                      .Take(15);

        foreach (var line in lines)
        {
            if (line.Length > 60 || line.Length < 4) continue;
            if (line.Contains('@') || line.Contains("http", StringComparison.OrdinalIgnoreCase)) continue;
            if (Regex.IsMatch(line, @"^(About|Overview|Description|Summary|Company|Location|Salary|Benefits|Requirements|Qualifications|Equal|Join|We\s+are|Who\s+we\s+are)\b", RegexOptions.IgnoreCase)) continue;
            if (Regex.IsMatch(line, @"\b(?:Engineer|Developer|Architect|Consultant|Specialist|Lead|Programmer|Analyst|Administrator)\b", RegexOptions.IgnoreCase))
            {
                string t = CleanTitle(line);
                if (IsValidTitle(t)) return t;
            }
        }

        string snippet    = jd[..Math.Min(800, jd.Length)];
        var phraseMatch   = Regex.Match(snippet, @"\b((?:Senior|Lead|Staff|Principal|Associate|Junior|Chief)?\s*(?:Full[- ]Stack|Backend|Frontend|Cloud|DevOps|Platform|Data|AI|Machine\s+Learning|\.NET|Java|Python|C#|Software|Application|Solutions?|Systems?)?\s*(?:Software\s+)?(?:Engineer|Developer|Architect|Specialist|Consultant|Programmer))\b", RegexOptions.IgnoreCase);
        if (phraseMatch.Success)
        {
            string t = CleanTitle(phraseMatch.Groups[1].Value);
            if (IsValidTitle(t)) return t;
        }

        return "";
    }

    public static string CleanTitle(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string t = raw.Trim();
        t = Regex.Replace(t, @"^[\s\-\*•#|:]+|[\s\-\*•#|:]+$", "").Trim();
        t = Regex.Replace(t, @"\s*\((?:Remote|Hybrid|Onsite|Full[\-\s]Time|Part[\-\s]Time|Contract|USA|India|[A-Z]{2})\)", "", RegexOptions.IgnoreCase).Trim();
        t = Regex.Replace(t, @"\s*[-–|]\s*(?:Remote|Hybrid|Onsite|Full[\-\s]Time|Part[\-\s]Time|Contract|USA|India|[A-Z]{2}).*$", "", RegexOptions.IgnoreCase).Trim();
        t = Regex.Replace(t, @"\s*[-–|].*$", "").Trim();
        return t;
    }

    public static bool IsValidTitle(string t) =>
        t.Length >= 4 && t.Length <= 50 &&
        Regex.IsMatch(t, @"\b(?:Engineer|Developer|Architect|Consultant|Specialist|Lead|Programmer|Analyst|Administrator)\b", RegexOptions.IgnoreCase) &&
        !Regex.IsMatch(t, @"\b(?:Years|Degree|Experience|Salary|Apply|Benefits|Equal)\b", RegexOptions.IgnoreCase);

    // ── ParsePatch (strict + lenient JSON parsing) ────────────────────────────

    private static TailoredPatch? ParsePatch(string raw, ResumeModel master, string jdText = "")
    {
        string json = StripCodeFences(raw.Trim());

        int braceStart = json.IndexOf('{');
        int braceEnd   = json.LastIndexOf('}');
        if (braceStart < 0 || braceEnd < braceStart)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("│  [LLM]  ⚠ Could not locate JSON object in response. Using master as-is.");
            Console.ResetColor();
            return null;
        }

        json = SanitizeJson(json[braceStart..(braceEnd + 1)]);

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // Target Role
            string targetRole = "";
            if (root.TryGetProperty("target_role", out var trEl) ||
                root.TryGetProperty("job_title",   out trEl)     ||
                root.TryGetProperty("role",         out trEl)     ||
                root.TryGetProperty("targetRole",   out trEl))
            {
                targetRole = CleanTitle(trEl.GetString() ?? "");
            }
            if (string.IsNullOrWhiteSpace(targetRole) && !string.IsNullOrWhiteSpace(jdText))
                targetRole = ExtractJobTitleFromJd(jdText);

            // Summary
            var summaryBullets = new List<string>();
            if (root.TryGetProperty("summary", out var sumEl) ||
                root.TryGetProperty("professional_summary", out sumEl) ||
                root.TryGetProperty("summary_bullets", out sumEl))
            {
                if (sumEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in sumEl.EnumerateArray())
                    {
                        var s = item.GetString();
                        if (!string.IsNullOrWhiteSpace(s))
                            summaryBullets.Add(s.Trim().TrimStart('•', '-', '*').Trim());
                    }
                }
                else if (sumEl.ValueKind == JsonValueKind.String)
                {
                    var s = sumEl.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        var sLines = s.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
                        if (sLines.Length > 1)
                        {
                            foreach (var sLine in sLines)
                            {
                                var trimmed = sLine.Trim().TrimStart('•', '-', '*').Trim();
                                if (!string.IsNullOrWhiteSpace(trimmed)) summaryBullets.Add(trimmed);
                            }
                        }
                        else
                        {
                            foreach (var sentence in Regex.Split(s, @"(?<=[.!?])\s+(?=[A-Z])"))
                            {
                                var trimmed = sentence.Trim();
                                if (!string.IsNullOrWhiteSpace(trimmed)) summaryBullets.Add(trimmed);
                            }
                        }
                    }
                }
            }
            summaryBullets = EnsureSummaryHasRoleAndFiveYears(summaryBullets, targetRole);

            // Experience
            var companyBullets    = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var indexedExpBullets = new List<List<string>>();

            if (root.TryGetProperty("experience", out var expEl) ||
                root.TryGetProperty("experience_bullets", out expEl) ||
                root.TryGetProperty("work_experience", out expEl))
            {
                if (expEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in expEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object)
                        {
                            string company = "";
                            if (item.TryGetProperty("company", out var compEl) ||
                                item.TryGetProperty("company_name", out compEl) ||
                                item.TryGetProperty("name", out compEl))
                                company = compEl.GetString() ?? "";

                            var bullets = new List<string>();
                            if (item.TryGetProperty("bullets", out var bEl) ||
                                item.TryGetProperty("bullet_points", out bEl) ||
                                item.TryGetProperty("points", out bEl) ||
                                item.TryGetProperty("responsibilities", out bEl))
                            {
                                if (bEl.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var b in bEl.EnumerateArray())
                                    {
                                        var bStr = b.GetString();
                                        if (!string.IsNullOrWhiteSpace(bStr))
                                            bullets.Add(bStr.Trim().TrimStart('•', '-', '*').Trim());
                                    }
                                }
                            }

                            if (!string.IsNullOrWhiteSpace(company) && bullets.Count > 0)
                                companyBullets[company] = bullets;
                            else if (bullets.Count > 0)
                                indexedExpBullets.Add(bullets);
                        }
                        else if (item.ValueKind == JsonValueKind.Array)
                        {
                            var bullets = new List<string>();
                            foreach (var b in item.EnumerateArray())
                            {
                                var bStr = b.GetString();
                                if (!string.IsNullOrWhiteSpace(bStr))
                                    bullets.Add(bStr.Trim().TrimStart('•', '-', '*').Trim());
                            }
                            if (bullets.Count > 0) indexedExpBullets.Add(bullets);
                        }
                    }
                }
            }

            // Skills
            var skills = new List<SkillGroup>();
            if (root.TryGetProperty("skills", out var skEl) ||
                root.TryGetProperty("technical_skills", out skEl))
            {
                if (skEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in skEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object)
                        {
                            string cat = "";
                            if (item.TryGetProperty("category", out var cEl) ||
                                item.TryGetProperty("name", out cEl) ||
                                item.TryGetProperty("group", out cEl))
                                cat = cEl.GetString() ?? "";

                            var items = new List<string>();
                            if (item.TryGetProperty("items", out var iEl) ||
                                item.TryGetProperty("skills", out iEl) ||
                                item.TryGetProperty("values", out iEl))
                            {
                                if (iEl.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var it in iEl.EnumerateArray())
                                    {
                                        var itStr = it.GetString();
                                        if (!string.IsNullOrWhiteSpace(itStr)) items.Add(itStr.Trim());
                                    }
                                }
                                else if (iEl.ValueKind == JsonValueKind.String)
                                {
                                    var itStr = iEl.GetString();
                                    if (!string.IsNullOrWhiteSpace(itStr))
                                        items.AddRange(itStr.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()));
                                }
                            }
                            if (!string.IsNullOrWhiteSpace(cat) && items.Count > 0)
                                skills.Add(new SkillGroup(cat, items));
                        }
                        else if (item.ValueKind == JsonValueKind.String)
                        {
                            var str = item.GetString();
                            if (!string.IsNullOrWhiteSpace(str))
                            {
                                int colon = str.IndexOf(':');
                                if (colon > 0)
                                {
                                    string cat     = str[..colon].Trim();
                                    var subItems   = str[(colon + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
                                    if (!string.IsNullOrWhiteSpace(cat) && subItems.Count > 0)
                                        skills.Add(new SkillGroup(cat, subItems));
                                }
                                else
                                {
                                    var existingAddl = skills.FirstOrDefault(s => s.Category.Equals("Additional Skills", StringComparison.OrdinalIgnoreCase));
                                    if (existingAddl is null)
                                        skills.Add(new SkillGroup("Additional Skills", [str.Trim()]));
                                    else
                                        existingAddl.Items.Add(str.Trim());
                                }
                            }
                        }
                    }
                }
                else if (skEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in skEl.EnumerateObject())
                    {
                        var items = new List<string>();
                        if (prop.Value.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var it in prop.Value.EnumerateArray())
                            {
                                var itStr = it.GetString();
                                if (!string.IsNullOrWhiteSpace(itStr)) items.Add(itStr.Trim());
                            }
                        }
                        else if (prop.Value.ValueKind == JsonValueKind.String)
                        {
                            var itStr = prop.Value.GetString();
                            if (!string.IsNullOrWhiteSpace(itStr))
                                items.AddRange(itStr.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()));
                        }
                        if (items.Count > 0) skills.Add(new SkillGroup(prop.Name, items));
                    }
                }
            }

            var patch = new TailoredPatch(
                TargetRole:          targetRole,
                Summary:             summaryBullets,
                ExperienceBullets:   indexedExpBullets,
                ProjectBullets:      [],
                Skills:              skills,
                CompanyBullets:      companyBullets,
                NamedProjectBullets: new(StringComparer.OrdinalIgnoreCase)
            );

            int totalExpBullets = companyBullets.Values.Sum(b => b.Count) + indexedExpBullets.Sum(b => b.Count);
            int rolesTailored   = companyBullets.Count + indexedExpBullets.Count;

            Console.ForegroundColor = ConsoleColor.Cyan;
            string roleMsg = !string.IsNullOrWhiteSpace(targetRole) ? $" [Role: '{targetRole}']" : "";
            Console.WriteLine($"│  [LLM]  ✓ Tailored:{roleMsg} {summaryBullets.Count} summary bullets, " +
                              $"{rolesTailored} roles customized ({totalExpBullets} bullets), " +
                              $"{skills.Count} skill groups");
            Console.ResetColor();

            return patch;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"│  [LLM]  ⚠ Parse error in strict JSON parser: {ex.Message}. Attempting lenient recovery...");
            Console.ResetColor();

            var recovered = LenientExtractPatch(raw, master, jdText);
            if (recovered is not null) return recovered;

            Console.ForegroundColor = ConsoleColor.DarkYellow;
            Console.WriteLine("│  [LLM]  ⚠ Could not recover patch. Falling back to master.");
            Console.ResetColor();
            return null;
        }
    }

    private static TailoredPatch? LenientExtractPatch(string raw, ResumeModel master, string jdText = "")
    {
        try
        {
            var summaryBullets    = new List<string>();
            var companyBullets    = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var indexedExpBullets = new List<List<string>>();
            var skills            = new List<SkillGroup>();

            var roleMatch  = Regex.Match(raw, @"""(?:target_role|job_title|role|targetRole)""\s*:\s*""((?:\\.|[^""\\])*)""\s*", RegexOptions.IgnoreCase);
            string targetRole = roleMatch.Success ? CleanTitle(Regex.Unescape(roleMatch.Groups[1].Value)) : "";
            if (string.IsNullOrWhiteSpace(targetRole) && !string.IsNullOrWhiteSpace(jdText))
                targetRole = ExtractJobTitleFromJd(jdText);

            var summaryMatch = Regex.Match(raw, @"""(?:summary|professional_summary|summary_bullets)""\s*:\s*\[([\s\S]*?)\]", RegexOptions.IgnoreCase);
            if (summaryMatch.Success)
            {
                foreach (Match bm in Regex.Matches(summaryMatch.Groups[1].Value, @"""((?:\\.|[^""\\])*)"""))
                {
                    string b = Regex.Unescape(bm.Groups[1].Value).Trim().TrimStart('•', '-', '*').Trim();
                    if (!string.IsNullOrWhiteSpace(b)) summaryBullets.Add(b);
                }
            }
            summaryBullets = EnsureSummaryHasRoleAndFiveYears(summaryBullets, targetRole);

            foreach (Match cm in Regex.Matches(raw, @"\{[^{}]*?""company""\s*:\s*""((?:\\.|[^""\\])*)""\s*[^{}]*?""bullets""\s*:\s*\[([\s\S]*?)\][^{}]*?\}", RegexOptions.IgnoreCase))
            {
                string company = Regex.Unescape(cm.Groups[1].Value).Trim();
                var bullets = new List<string>();
                foreach (Match bm in Regex.Matches(cm.Groups[2].Value, @"""((?:\\.|[^""\\])*)"""))
                {
                    string b = Regex.Unescape(bm.Groups[1].Value).Trim().TrimStart('•', '-', '*').Trim();
                    if (!string.IsNullOrWhiteSpace(b)) bullets.Add(b);
                }
                if (!string.IsNullOrWhiteSpace(company) && bullets.Count > 0)
                    companyBullets[company] = bullets;
            }

            foreach (Match sm in Regex.Matches(raw, @"\{[^{}]*?""category""\s*:\s*""((?:\\.|[^""\\])*)""\s*[^{}]*?""items""\s*:\s*\[([\s\S]*?)\][^{}]*?\}", RegexOptions.IgnoreCase))
            {
                string cat = Regex.Unescape(sm.Groups[1].Value).Trim();
                var items = new List<string>();
                foreach (Match im in Regex.Matches(sm.Groups[2].Value, @"""((?:\\.|[^""\\])*)"""))
                {
                    string it = Regex.Unescape(im.Groups[1].Value).Trim();
                    if (!string.IsNullOrWhiteSpace(it)) items.Add(it);
                }
                if (!string.IsNullOrWhiteSpace(cat) && items.Count > 0)
                    skills.Add(new SkillGroup(cat, items));
            }

            if (summaryBullets.Count == 0 && companyBullets.Count == 0 && skills.Count == 0)
                return null;

            int totalExpBullets = companyBullets.Values.Sum(b => b.Count);
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"│  [LLM]  ✓ Recovered via lenient parser: {summaryBullets.Count} summary bullets, " +
                              $"{companyBullets.Count} roles ({totalExpBullets} bullets), {skills.Count} skill groups");
            Console.ResetColor();

            return new TailoredPatch(
                TargetRole:          targetRole,
                Summary:             summaryBullets,
                ExperienceBullets:   indexedExpBullets,
                ProjectBullets:      [],
                Skills:              skills,
                CompanyBullets:      companyBullets,
                NamedProjectBullets: new(StringComparer.OrdinalIgnoreCase)
            );
        }
        catch { return null; }
    }

    private static string CleanJobDescription(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string cleaned = Regex.Replace(text, @"\r\n|\r", "\n");
        cleaned = Regex.Replace(cleaned, @"\n{3,}", "\n\n");
        return cleaned.Trim();
    }

    private static string StripCodeFences(string text) =>
        Regex.Replace(text, @"^```[a-zA-Z]*\n?([\s\S]*?)\n?```$", "$1", RegexOptions.Multiline).Trim();
}
