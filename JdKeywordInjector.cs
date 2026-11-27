// JdKeywordInjector.cs
// Deterministic post-processor that extracts every technology / keyword from the
// job description and injects any missing ones directly into the resume skill groups.
// Two-pass approach:
//   Pass 1 — KnownTech: a comprehensive static dictionary of 200+ technologies
//            (merged from AtsScorer.TechDictionary + additional industry terms).
//   Pass 2 — Dynamic extraction: regex-based scan for multi-word capitalized terms
//            and quoted/comma-separated tech lists that aren't in KnownTech,
//            so brand-new or niche technologies are never missed.

using System.Text.RegularExpressions;

namespace ResumeTailor;

public static class JdKeywordInjector
{
    // ── Comprehensive static dictionary ────────────────────────────────────────
    // (display name, category bucket, regex pattern to match in JD)
    // Merged from the original list + every entry in AtsScorer.TechDictionary
    // so no known technology is ever missed.
    private static readonly (string Display, string Category, string Pattern)[] KnownTech =
    [
        // ── Programming Languages ──────────────────────────────────────────────
        ("C#",              "Programming Languages",          @"(?:^|[\s,;/\(])C#(?=[\s,;/\)]|$)"),
        ("Python",          "Programming Languages",          @"\bPython\b"),
        ("Java",            "Programming Languages",          @"\bJava\b(?!\s*Script)"),
        ("JavaScript",      "Programming Languages",          @"\bJavaScript\b"),
        ("TypeScript",      "Programming Languages",          @"\bTypeScript\b"),
        ("C++",             "Programming Languages",          @"(?:^|[\s,;/\(])C\+\+(?=[\s,;/\)]|$)"),
        ("C",               "Programming Languages",          @"(?:^|[\s,;/\(])C(?=[\s,;/\)]|$)"),
        ("Go",              "Programming Languages",          @"\bGo(?:lang)?\b"),
        ("Rust",            "Programming Languages",          @"\bRust\b"),
        ("Kotlin",          "Programming Languages",          @"\bKotlin\b"),
        ("Scala",           "Programming Languages",          @"\bScala\b"),
        ("Ruby",            "Programming Languages",          @"\bRuby\b"),
        ("Swift",           "Programming Languages",          @"\bSwift\b"),
        ("Objective-C",     "Programming Languages",          @"\bObjective[\-\s]C\b"),
        ("PHP",             "Programming Languages",          @"\bPHP\b"),
        ("Bash",            "Programming Languages",          @"\bBash\b"),
        ("Shell Scripting", "Programming Languages",          @"\bShell(?:\s+scripting)?\b"),
        ("PowerShell",      "Programming Languages",          @"\bPowerShell\b"),
        ("T-SQL",           "Programming Languages",          @"\bT-SQL\b"),
        ("PL/SQL",          "Programming Languages",          @"\bPL/SQL\b"),
        ("R",               "Programming Languages",          @"(?:^|[\s,;/\(])R(?=[\s,;/\)]|$)"),
        ("Dart",            "Programming Languages",          @"\bDart\b"),

        // ── .NET / C# Ecosystem ────────────────────────────────────────────────
        (".NET",            "Frameworks & Libraries",         @"(?:^|[\s,;/\(])\.NET(?=[\s,;/\)]|$)"),
        (".NET Core",       "Frameworks & Libraries",         @"\.NET\s+Core\b"),
        ("ASP.NET",         "Frameworks & Libraries",         @"\bASP\.NET\b"),
        ("ASP.NET Core",    "Frameworks & Libraries",         @"\bASP\.NET\s+Core\b"),
        ("Web API",         "Frameworks & Libraries",         @"\bWeb\s+API\b"),
        ("Entity Framework","Frameworks & Libraries",         @"\bEntity\s+Framework\b"),
        ("EF Core",         "Frameworks & Libraries",         @"\bEF\s+Core\b"),
        ("LINQ",            "Frameworks & Libraries",         @"\bLINQ\b"),
        ("WPF",             "Frameworks & Libraries",         @"\bWPF\b"),
        ("WCF",             "Frameworks & Libraries",         @"\bWCF\b"),
        ("Blazor",          "Frameworks & Libraries",         @"\bBlazor\b"),
        ("MVVM",            "Architecture & Design",          @"\bMVVM\b"),
        ("SignalR",         "Frameworks & Libraries",         @"\bSignalR\b"),

        // ── Web / Frontend ─────────────────────────────────────────────────────
        ("React",           "Web Technologies",               @"\bReact(?:\.js|JS)?\b(?!\s+Native)"),
        ("React Native",    "Web Technologies",               @"\bReact\s+Native\b"),
        ("Redux",           "Web Technologies",               @"\bRedux\b"),
        ("Angular",         "Web Technologies",               @"\bAngular(?:JS)?\b"),
        ("NgRx",            "Web Technologies",               @"\bNgRx\b"),
        ("Vue",             "Web Technologies",               @"\bVue(?:\.js|JS)?\b"),
        ("Node.js",         "Web Technologies",               @"\bNode(?:\.js|JS)?\b"),
        ("Next.js",         "Web Technologies",               @"\bNext(?:\.js|JS)?\b"),
        ("Express",         "Web Technologies",               @"\bExpress(?:\.js|JS)?\b"),
        ("HTML5",           "Web Technologies",               @"\bHTML5?\b"),
        ("CSS3",            "Web Technologies",               @"\bCSS3?\b"),
        ("Tailwind",        "Web Technologies",               @"\bTailwind(?:\s+CSS)?\b"),
        ("Bootstrap",       "Web Technologies",               @"\bBootstrap\b"),
        ("Webpack",         "Web Technologies",               @"\bWebpack\b"),
        ("Vite",            "Web Technologies",               @"\bVite\b"),
        ("jQuery",          "Web Technologies",               @"\bjQuery\b"),

        // ── Backend / Frameworks ───────────────────────────────────────────────
        ("GraphQL",         "Backend & Frameworks",           @"\bGraphQL\b"),
        ("gRPC",            "Backend & Frameworks",           @"\bgRPC\b"),
        ("Spring Boot",     "Backend & Frameworks",           @"\bSpring\s+Boot\b"),
        ("Spring",          "Backend & Frameworks",           @"\bSpring\b"),
        ("Django",          "Backend & Frameworks",           @"\bDjango\b"),
        ("Flask",           "Backend & Frameworks",           @"\bFlask\b"),
        ("FastAPI",         "Backend & Frameworks",           @"\bFastAPI\b"),
        ("Ruby on Rails",   "Backend & Frameworks",           @"\bRails\b|\bRuby\s+on\s+Rails\b"),
        ("REST",            "Backend & Frameworks",           @"\bREST(?:ful)?\b"),
        ("REST APIs",       "Backend & Frameworks",           @"\bREST\s+APIs?\b"),
        ("Microservices",   "Architecture & Design",          @"\bMicroservices?\b"),

        // ── Databases ──────────────────────────────────────────────────────────
        ("SQL",             "Databases",                      @"\bSQL\b"),
        ("SQL Server",      "Databases",                      @"\bSQL\s+Server\b"),
        ("PostgreSQL",      "Databases",                      @"\bPostgreSQL\b|\bPostgres\b"),
        ("MySQL",           "Databases",                      @"\bMySQL\b"),
        ("Oracle",          "Databases",                      @"\bOracle\b"),
        ("MongoDB",         "Databases",                      @"\bMongoDB?\b"),
        ("Cosmos DB",       "Databases",                      @"\bCosmos\s+DB\b"),
        ("Redis",           "Databases",                      @"\bRedis\b"),
        ("DynamoDB",        "Databases",                      @"\bDynamoDB\b"),
        ("Elasticsearch",   "Databases",                      @"\bElasticsearch\b|\bElastic\s+Search\b"),
        ("Aurora",          "Databases",                      @"\bAurora\b"),
        ("Cassandra",       "Databases",                      @"\bCassandra\b"),
        ("Neo4j",           "Databases",                      @"\bNeo4j\b"),
        ("ClickHouse",      "Databases",                      @"\bClickHouse\b"),
        ("Memcached",       "Databases",                      @"\bMemcached\b"),
        ("CouchDB",         "Databases",                      @"\bCouchDB\b"),
        ("Snowflake",       "Databases",                      @"\bSnowflake\b"),
        ("Redshift",        "Databases",                      @"\bRedshift\b"),
        ("BigQuery",        "Databases",                      @"\bBigQuery\b"),
        ("Firebase",        "Databases",                      @"\bFirebase\b"),
        ("SQLite",          "Databases",                      @"\bSQLite\b"),

        // ── Cloud Platforms — AWS ──────────────────────────────────────────────
        ("AWS",             "Cloud Platforms",                @"\bAWS\b"),
        ("Amazon EC2",      "Cloud Platforms",                @"\bEC2\b"),
        ("Amazon S3",       "Cloud Platforms",                @"\bS3\b"),
        ("AWS Lambda",      "Cloud Platforms",                @"\bLambda\b"),
        ("AWS ECS",         "Cloud Platforms",                @"\bECS\b"),
        ("AWS EKS",         "Cloud Platforms",                @"\bEKS\b"),
        ("AWS Fargate",     "Cloud Platforms",                @"\bFargate\b"),
        ("AWS CDK",         "Cloud Platforms",                @"\bCDK\b"),
        ("AWS CloudFormation","Cloud Platforms",              @"\bCloudFormation\b"),
        ("Amazon SQS",      "Cloud Platforms",                @"\bSQS\b"),
        ("AWS SNS",         "Cloud Platforms",                @"\bSNS\b"),
        ("AWS RDS",         "Cloud Platforms",                @"\bRDS\b"),
        ("CloudWatch",      "Cloud Platforms",                @"\bCloudWatch\b"),
        ("AWS IAM",         "Cloud Platforms",                @"\bIAM\b"),
        ("AWS VPC",         "Cloud Platforms",                @"\bVPC\b"),
        ("AWS Route 53",    "Cloud Platforms",                @"\bRoute\s+53\b"),
        ("AWS API Gateway", "Cloud Platforms",                @"\bAPI\s+Gateway\b"),
        ("AWS Glue",        "Cloud Platforms",                @"\bAWS\s+Glue\b"),
        ("AWS Kinesis",     "Cloud Platforms",                @"\bKinesis\b"),
        ("AWS Step Functions","Cloud Platforms",              @"\bStep\s+Functions\b"),
        ("AWS Secrets Manager","Cloud Platforms",             @"\bSecrets\s+Manager\b"),
        ("AWS CodeBuild",   "Cloud Platforms",                @"\bCodeBuild\b"),
        ("AWS CodeDeploy",  "Cloud Platforms",                @"\bCodeDeploy\b"),
        ("AWS Elastic Beanstalk","Cloud Platforms",           @"\bElastic\s+Beanstalk\b"),
        ("AWS Cognito",     "Cloud Platforms",                @"\bCognito\b"),

        // ── Cloud Platforms — Azure ────────────────────────────────────────────
        ("Azure",           "Cloud Platforms",                @"\bAzure\b"),
        ("Azure DevOps",    "Cloud Platforms",                @"\bAzure\s+DevOps\b"),
        ("Azure AD",        "Cloud Platforms",                @"\bAzure\s+AD\b|\bEntra\s+ID\b"),
        ("Azure Service Bus","Cloud Platforms",               @"\bAzure\s+Service\s+Bus\b"),
        ("Azure Functions", "Cloud Platforms",                @"\bAzure\s+Functions\b"),
        ("AKS",             "Cloud Platforms",                @"\bAKS\b"),
        ("Application Insights","Cloud Platforms",            @"\bApplication\s+Insights\b"),
        ("Azure Boards",    "Cloud Platforms",                @"\bAzure\s+Boards\b"),

        // ── Cloud Platforms — GCP & other ──────────────────────────────────────
        ("GCP",             "Cloud Platforms",                @"\bGCP\b|\bGoogle\s+Cloud\b"),

        // ── Containers / Orchestration ─────────────────────────────────────────
        ("Docker",          "DevOps & ORM Tools",             @"\bDocker\b"),
        ("Kubernetes",      "DevOps & ORM Tools",             @"\bKubernetes\b|\bK8s\b"),

        // ── DevOps / CI-CD ─────────────────────────────────────────────────────
        ("Terraform",       "DevOps & ORM Tools",             @"\bTerraform\b"),
        ("Ansible",         "DevOps & ORM Tools",             @"\bAnsible\b"),
        ("Helm",            "DevOps & ORM Tools",             @"\bHelm\b"),
        ("Pulumi",          "DevOps & ORM Tools",             @"\bPulumi\b"),
        ("Jenkins",         "DevOps & ORM Tools",             @"\bJenkins\b"),
        ("CircleCI",        "DevOps & ORM Tools",             @"\bCircleCI\b"),
        ("GitOps",          "DevOps & ORM Tools",             @"\bGitOps\b"),
        ("GitHub Actions",  "DevOps & ORM Tools",             @"\bGitHub\s+Actions\b"),
        ("GitLab",          "DevOps & ORM Tools",             @"\bGitLab\b"),
        ("GitHub",          "DevOps & ORM Tools",             @"\bGitHub\b"),
        ("CI/CD",           "DevOps & ORM Tools",             @"\bCI/CD\b|\bCI\s*/\s*CD\b"),
        ("IIS",             "DevOps & ORM Tools",             @"\bIIS\b"),
        ("Nginx",           "DevOps & ORM Tools",             @"\bNginx\b"),
        ("ArgoCD",          "DevOps & ORM Tools",             @"\bArgoCD\b|\bArgo\s+CD\b"),

        // ── Messaging / Streaming ──────────────────────────────────────────────
        ("Kafka",           "Messaging & Distributed Systems",@"\bKafka\b"),
        ("RabbitMQ",        "Messaging & Distributed Systems",@"\bRabbitMQ\b"),
        ("ActiveMQ",        "Messaging & Distributed Systems",@"\bActiveMQ\b"),
        ("Apache Spark",    "Messaging & Distributed Systems",@"\bSpark\b"),
        ("Apache Flink",    "Messaging & Distributed Systems",@"\bFlink\b"),
        ("CQRS",            "Architecture & Design",          @"\bCQRS\b"),
        ("Event-Driven",    "Architecture & Design",          @"\bEvent[\-\s]Driven\b"),

        // ── Security / Auth ────────────────────────────────────────────────────
        ("OAuth",           "Security & Authentication",      @"\bOAuth\b"),
        ("OAuth 2.0",       "Security & Authentication",      @"\bOAuth\s*2\.?0?\b"),
        ("JWT",             "Security & Authentication",      @"\bJWT\b"),
        ("SAML",            "Security & Authentication",      @"\bSAML\b"),
        ("Active Directory","Security & Authentication",      @"\bActive\s+Directory\b"),
        ("RBAC",            "Security & Authentication",      @"\bRBAC\b"),
        ("SSO",             "Security & Authentication",      @"\bSSO\b|\bSingle\s+Sign[\-\s]On\b"),

        // ── Testing ────────────────────────────────────────────────────────────
        ("NUnit",           "Testing & Quality",              @"\bNUnit\b"),
        ("xUnit",           "Testing & Quality",              @"\bxUnit\b"),
        ("MSTest",          "Testing & Quality",              @"\bMSTest\b"),
        ("Jest",            "Testing & Quality",              @"\bJest\b"),
        ("Jasmine",         "Testing & Quality",              @"\bJasmine\b"),
        ("Karma",           "Testing & Quality",              @"\bKarma\b"),
        ("Selenium",        "Testing & Quality",              @"\bSelenium\b"),
        ("Cypress",         "Testing & Quality",              @"\bCypress\b"),
        ("Postman",         "Testing & Quality",              @"\bPostman\b"),
        ("Swagger",         "Testing & Quality",              @"\bSwagger\b|\bOpenAPI\b"),
        ("TDD",             "Testing & Quality",              @"\bTDD\b|\bTest[\-\s]Driven\b"),
        ("BDD",             "Testing & Quality",              @"\bBDD\b|\bBehavior[\-\s]Driven\b"),
        ("SonarQube",       "Testing & Quality",              @"\bSonarQube\b"),
        ("Playwright",      "Testing & Quality",              @"\bPlaywright\b"),
        ("Moq",             "Testing & Quality",              @"\bMoq\b"),

        // ── AI / ML ────────────────────────────────────────────────────────────
        ("AI",              "Artificial Intelligence and Machine Learning", @"\bAI\b|\bArtificial\s+Intelligence\b"),
        ("Machine Learning","Artificial Intelligence and Machine Learning", @"\bMachine\s+Learning\b|\bML\b"),
        ("LLM",             "Artificial Intelligence and Machine Learning", @"\bLLM\b|\bLarge\s+Language\s+Model\b"),
        ("RAG",             "Artificial Intelligence and Machine Learning", @"\bRAG\b|\bRetrieval[\-\s]Augmented\b"),
        ("PyTorch",         "Artificial Intelligence and Machine Learning", @"\bPyTorch\b"),
        ("TensorFlow",      "Artificial Intelligence and Machine Learning", @"\bTensorFlow\b"),
        ("Hugging Face",    "Artificial Intelligence and Machine Learning", @"\bHugging\s+Face\b"),
        ("OpenAI",          "Artificial Intelligence and Machine Learning", @"\bOpenAI\b"),
        ("SageMaker",       "Artificial Intelligence and Machine Learning", @"\bSageMaker\b"),
        ("Embeddings",      "Artificial Intelligence and Machine Learning", @"\bEmbeddings?\b"),
        ("Vector Database", "Artificial Intelligence and Machine Learning", @"\bVector\s+Database\b|\bVector\s+DB\b"),
        ("Prompt Engineering","Artificial Intelligence and Machine Learning", @"\bPrompt\s+Engineering\b"),
        ("Fine-Tuning",     "Artificial Intelligence and Machine Learning", @"\bFine[\-\s]Tun(?:e|ing)\b"),
        ("Ollama",          "Artificial Intelligence and Machine Learning", @"\bOllama\b"),
        ("LangChain",       "Artificial Intelligence and Machine Learning", @"\bLangChain\b"),

        // ── Monitoring / Observability ─────────────────────────────────────────
        ("Prometheus",      "Monitoring & Observability",     @"\bPrometheus\b"),
        ("Grafana",         "Monitoring & Observability",     @"\bGrafana\b"),
        ("Datadog",         "Monitoring & Observability",     @"\bDatadog\b|\bDataDog\b"),
        ("OpenTelemetry",   "Monitoring & Observability",     @"\bOpenTelemetry\b"),
        ("AWS X-Ray",       "Monitoring & Observability",     @"\bX[\-\s]Ray\b"),
        ("Splunk",          "Monitoring & Observability",     @"\bSplunk\b"),
        ("ELK Stack",       "Monitoring & Observability",     @"\bELK\b"),
        ("New Relic",       "Monitoring & Observability",     @"\bNew\s+Relic\b"),
        ("PagerDuty",       "Monitoring & Observability",     @"\bPagerDuty\b"),

        // ── Architecture & Design ──────────────────────────────────────────────
        ("Serverless",      "Architecture & Design",          @"\bServerless\b"),
        ("Service Mesh",    "Architecture & Design",          @"\bService\s+Mesh\b"),
        ("Istio",           "Architecture & Design",          @"\bIstio\b"),
        ("Clean Architecture","Architecture & Design",        @"\bClean\s+Architecture\b"),
        ("SOLID",           "Architecture & Design",          @"\bSOLID\b"),
        ("Dependency Injection","Architecture & Design",      @"\bDependency\s+Injection\b"),
        ("Repository Pattern","Architecture & Design",        @"\bRepository\s+Pattern\b"),
        ("Design Patterns", "Architecture & Design",          @"\bDesign\s+Patterns\b"),
        ("Domain-Driven Design","Architecture & Design",      @"\bDDD\b|\bDomain[\-\s]Driven\b"),
        ("Saga Pattern",    "Architecture & Design",          @"\bSaga\s+Pattern\b"),

        // ── Methodologies ──────────────────────────────────────────────────────
        ("Agile",           "Methodologies",                  @"\bAgile\b"),
        ("Scrum",           "Methodologies",                  @"\bScrum\b"),
        ("Kanban",          "Methodologies",                  @"\bKanban\b"),
        ("DevOps",          "Methodologies",                  @"\bDevOps\b"),
        ("SRE",             "Methodologies",                  @"\bSRE\b|\bSite\s+Reliability\b"),
        ("SDLC",            "Methodologies",                  @"\bSDLC\b"),
        ("Sprint Planning", "Methodologies",                  @"\bSprint\s+Planning\b"),

        // ── Project Management Tools ───────────────────────────────────────────
        ("Jira",            "Project Management",             @"\bJira\b"),
        ("Confluence",      "Project Management",             @"\bConfluence\b"),
        ("ServiceNow",      "Project Management",             @"\bServiceNow\b"),

        // ── Mobile ─────────────────────────────────────────────────────────────
        ("iOS",             "Mobile Development",             @"\biOS\b"),
        ("iOS SDK",         "Mobile Development",             @"\biOS\s+SDK\b"),
        ("UIKit",           "Mobile Development",             @"\bUIKit\b"),
        ("SwiftUI",         "Mobile Development",             @"\bSwiftUI\b"),
        ("Combine",         "Mobile Development",             @"\bCombine\b"),
        ("Xcode",           "Mobile Development",             @"\bXcode\b"),
        ("CocoaPods",       "Mobile Development",             @"\bCocoaPods\b"),
        ("CoreData",        "Mobile Development",             @"\bCore\s*Data\b"),
        ("Android",         "Mobile Development",             @"\bAndroid\b"),
        ("Flutter",         "Mobile Development",             @"\bFlutter\b"),

        // ── Data Engineering ───────────────────────────────────────────────────
        ("ETL",             "Data Engineering",               @"\bETL\b"),
        ("Apache Airflow",  "Data Engineering",               @"\bAirflow\b"),
        ("dbt",             "Data Engineering",               @"\bdbt\b"),
        ("Databricks",      "Data Engineering",               @"\bDatabricks\b"),
        ("Data Pipeline",   "Data Engineering",               @"\bData\s+Pipeline\b"),
    ];

    /// <summary>
    /// Scans the job description for every technology in KnownTech AND dynamically
    /// extracts additional tech terms, then injects any missing ones into the
    /// resume skill groups. Purely deterministic — no LLM.
    /// </summary>
    public static ResumeModel InjectJdKeywords(string jobDescription, ResumeModel resume)
    {
        if (string.IsNullOrWhiteSpace(jobDescription))
            return resume;

        // ── Pass 1: Known technology dictionary ───────────────────────────────
        var jdMatches = KnownTech
            .Where(t => Regex.IsMatch(jobDescription, t.Pattern, RegexOptions.IgnoreCase))
            .ToList();

        var existingSkills = new HashSet<string>(
            resume.Skills.SelectMany(g => g.Items),
            StringComparer.OrdinalIgnoreCase);

        var missing = jdMatches
            .Where(t => !existingSkills.Contains(t.Display))
            .ToList();

        // ── Pass 2: Dynamic extraction for techs not in KnownTech ─────────────
        var dynamicKeywords = ExtractDynamicKeywords(jobDescription);
        var knownDisplays = new HashSet<string>(
            KnownTech.Select(t => t.Display), StringComparer.OrdinalIgnoreCase);

        var dynamicMissing = dynamicKeywords
            .Where(kw => !knownDisplays.Contains(kw) && !existingSkills.Contains(kw))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (missing.Count == 0 && dynamicMissing.Count == 0)
            return resume;

        // ── Merge pass-1 results by category ──────────────────────────────────
        var byCategory = missing
            .GroupBy(t => t.Category, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(t => t.Display).ToList(), StringComparer.OrdinalIgnoreCase);

        // ── Add pass-2 dynamic results to "Additional Technologies" ───────────
        if (dynamicMissing.Count > 0)
        {
            const string dynCat = "Additional Technologies";
            if (!byCategory.TryGetValue(dynCat, out var dynList))
            {
                dynList = new List<string>();
                byCategory[dynCat] = dynList;
            }
            dynList.AddRange(dynamicMissing);
        }

        var newSkills = resume.Skills.Select(group =>
        {
            // Try exact match first, then fuzzy substring match
            string? matchKey = byCategory.Keys.FirstOrDefault(k =>
                k.Equals(group.Category, StringComparison.OrdinalIgnoreCase) ||
                group.Category.Contains(k, StringComparison.OrdinalIgnoreCase) ||
                k.Contains(group.Category, StringComparison.OrdinalIgnoreCase));

            if (matchKey is not null && byCategory.TryGetValue(matchKey, out var additions))
            {
                byCategory.Remove(matchKey);
                var combined = new List<string>(group.Items);
                foreach (var item in additions)
                    if (!combined.Any(x => x.Equals(item, StringComparison.OrdinalIgnoreCase)))
                        combined.Add(item);
                return group with { Items = combined };
            }
            return group;
        }).ToList();

        foreach (var (cat, items) in byCategory)
            if (items.Count > 0)
                newSkills.Add(new SkillGroup(cat, items));

        int totalInjected = missing.Count + dynamicMissing.Count;
        var allNames = missing.Select(t => t.Display).Concat(dynamicMissing);

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"│  [JDI]  + Injected {totalInjected} JD keyword(s) into skills: {string.Join(", ", allNames)}");
        Console.ResetColor();

        return resume with { Skills = newSkills };
    }

    // ── Dynamic keyword extraction ─────────────────────────────────────────────
    // Catches technologies not in the static KnownTech dictionary by scanning
    // the JD for patterns like:
    //   - Capitalized multi-word terms (e.g. "Apache Hadoop", "Spring Cloud")
    //   - Common tech list patterns: "experience with X, Y, Z"
    //   - Abbreviations/acronyms (2-6 uppercase letters)

    // Words that look like tech but aren't — prevents false positives
    private static readonly HashSet<string> DynamicStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        // Generic job-description words that match capitalized patterns
        "The", "This", "That", "These", "Those", "With", "From", "Into", "About",
        "Will", "Must", "Should", "Would", "Could", "Shall", "May", "Can",
        "Your", "Our", "Their", "You", "They", "What", "Which", "Where", "When",
        "How", "Who", "Why", "All", "Any", "Both", "Each", "Few", "More", "Most",
        "Other", "Some", "Such", "Very", "Also", "Just", "Like", "Only", "Even",
        "Join", "Lead", "Help", "Work", "Build", "Create", "Develop", "Design",
        "Drive", "Deliver", "Support", "Manage", "Define", "Apply", "Please",
        "Based", "Well", "Strong", "Senior", "Junior", "Staff", "Principal",
        "Lead", "Manager", "Director", "Engineer", "Developer", "Architect",
        "Team", "Teams", "Role", "Position", "Experience", "Opportunity",
        "Company", "Location", "Remote", "Hybrid", "Onsite", "Full-Time",
        "Part-Time", "Contract", "Salary", "Benefits", "Equal", "Employer",
        "Requirements", "Qualifications", "Responsibilities", "Preferred",
        "Required", "Minimum", "Bachelor", "Master", "Degree", "Education",
        "Years", "Year", "Plus", "Including", "Across", "Within", "Between",
        "Through", "Using", "Level", "Deep", "Proven", "Demonstrated",
        "Excellent", "Outstanding", "Exceptional", "Ability", "Knowledge",
        "Understanding", "Familiarity", "Proficiency", "Expertise",
        "USA", "India", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday",
        "January", "February", "March", "April", "June", "July", "August",
        "September", "October", "November", "December", "EOE", "EEO",
        "We", "Are", "Is", "Be", "Been", "Being", "Have", "Has", "Had",
        "Do", "Does", "Did", "Not", "But", "And", "For", "Nor",
    };

    /// <summary>
    /// Dynamically extracts likely technology keywords from the JD that aren't
    /// in the static KnownTech dictionary. Uses multiple regex strategies.
    /// </summary>
    private static List<string> ExtractDynamicKeywords(string jd)
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Strategy 1: Capitalized compound terms (2-3 words) that look like tech names
        // e.g. "Apache Kafka", "Spring Cloud", "Service Mesh"
        foreach (Match m in Regex.Matches(jd, @"\b([A-Z][a-z]+(?:\s+[A-Z][a-z]+){1,2})\b"))
        {
            string term = m.Groups[1].Value.Trim();
            if (!DynamicStopWords.Contains(term) && term.Length >= 4)
                candidates.Add(term);
        }

        // Strategy 2: Acronyms (2-6 uppercase letters) — e.g. "NATS", "GRPC", "AMQP"
        foreach (Match m in Regex.Matches(jd, @"(?:^|[\s,;/\(])([A-Z]{2,6})(?=[\s,;/\)]|$)"))
        {
            string term = m.Groups[1].Value.Trim();
            if (!DynamicStopWords.Contains(term) && term.Length >= 2)
                candidates.Add(term);
        }

        // Strategy 3: Terms in "experience with/in X, Y, and Z" tech-list patterns
        var listPatterns = new[]
        {
            @"(?:experience|proficiency|expertise|knowledge|familiarity|skilled)\s+(?:with|in|using|of)\s+([^.]{10,200})",
            @"(?:technologies|tools|frameworks|languages|platforms|services)\s*(?:include|such as|like|:)\s*([^.]{10,200})",
            @"(?:working with|hands-on with|exposure to)\s+([^.]{10,200})",
        };

        foreach (var pattern in listPatterns)
        {
            foreach (Match m in Regex.Matches(jd, pattern, RegexOptions.IgnoreCase))
            {
                string listText = m.Groups[1].Value;
                // Split on commas, "and", "or", semicolons
                var items = Regex.Split(listText, @"\s*[,;]\s*|\s+and\s+|\s+or\s+", RegexOptions.IgnoreCase);
                foreach (var item in items)
                {
                    string clean = item.Trim().TrimEnd('.', '!', ')', ']');
                    // Keep only plausible tech names (1-4 words, at least one capitalized word or known pattern)
                    if (clean.Length >= 2 && clean.Length <= 40 &&
                        clean.Split(' ').Length <= 4 &&
                        !DynamicStopWords.Contains(clean) &&
                        Regex.IsMatch(clean, @"[A-Z]|[a-z]+\.[a-z]+|[a-z]+JS\b", RegexOptions.None))
                    {
                        candidates.Add(clean);
                    }
                }
            }
        }

        // Strategy 4: CamelCase / PascalCase compound words (e.g. "FastAPI", "GraphQL", "OpenTelemetry")
        foreach (Match m in Regex.Matches(jd, @"\b([A-Z][a-z]+(?:[A-Z][a-z]*)+)\b"))
        {
            string term = m.Groups[1].Value;
            if (!DynamicStopWords.Contains(term) && term.Length >= 4)
                candidates.Add(term);
        }

        // Strategy 5: tech.js / tech.io / tech.net style names
        foreach (Match m in Regex.Matches(jd, @"\b([A-Za-z]+\.(?:js|ts|io|net|py|rb|go|rs|css|html))\b", RegexOptions.IgnoreCase))
        {
            candidates.Add(m.Groups[1].Value);
        }

        // Filter out single very-common English words that slip through
        candidates.RemoveWhere(c =>
            DynamicStopWords.Contains(c) ||
            c.Length < 2 ||
            Regex.IsMatch(c, @"^(the|and|for|are|but|not|you|all|can|had|her|was|one|our|out)$", RegexOptions.IgnoreCase));

        return candidates.ToList();
    }

    /// <summary>
    /// Merges LLM-generated bullets WITH the master original bullets so no
    /// existing bullet is ever lost. Master bullets come first, then any
    /// genuinely new LLM bullets are appended (near-duplicate deduplication).
    /// </summary>
    public static ResumeModel MergeExistingBullets(ResumeModel tailored, ResumeModel master)
    {
        var mergedExperience = tailored.Experience.Select((tailoredEntry, i) =>
        {
            var masterEntry = master.Experience.FirstOrDefault(m =>
                NormalizeCompany(m.Company).Contains(NormalizeCompany(tailoredEntry.Company), StringComparison.OrdinalIgnoreCase) ||
                NormalizeCompany(tailoredEntry.Company).Contains(NormalizeCompany(m.Company), StringComparison.OrdinalIgnoreCase));

            masterEntry ??= i < master.Experience.Count ? master.Experience[i] : null;

            if (masterEntry is null || masterEntry.Bullets.Count == 0)
                return tailoredEntry;

            // Always start with every original master bullet
            var merged = new List<string>(masterEntry.Bullets);

            // Append any genuinely new LLM bullets that are not near-duplicates
            foreach (var llmBullet in tailoredEntry.Bullets)
                if (!IsNearDuplicate(llmBullet, merged))
                    merged.Add(llmBullet);

            return tailoredEntry with { Bullets = merged };
        }).ToList();

        return tailored with { Experience = mergedExperience };
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static string NormalizeCompany(string name) =>
        Regex.Replace(name, @"\b(?:Hyderabad|India|USA|Remote|LLC|LLP|Ltd|Inc|Corp|Pvt)\b|Client:.*|[,\(\)]",
            "", RegexOptions.IgnoreCase).Trim();

    private static bool IsNearDuplicate(string candidate, IEnumerable<string> existing)
    {
        var candWords = TokenizeWords(candidate);
        if (candWords.Count == 0) return true;
        foreach (var ex in existing)
        {
            var exWords = TokenizeWords(ex);
            if (exWords.Count == 0) continue;
            int shared = candWords.Count(w => exWords.Contains(w));
            double overlap = (double)shared / Math.Max(candWords.Count, exWords.Count);
            if (overlap >= 0.60) return true;
        }
        return false;
    }

    private static HashSet<string> TokenizeWords(string text) =>
        new(Regex.Matches(text.ToLowerInvariant(), @"\b[a-z]{3,}\b")
            .Select(m => m.Value), StringComparer.OrdinalIgnoreCase);
}
