using System.Text.RegularExpressions;

namespace ResumeTailor;

public record AtsScoreResult(
    int          ScorePercentage,
    List<string> MatchedKeywords,
    List<string> MissingKeywords,
    string       MatchRating);

/// <summary>
/// Evaluates the ATS (Applicant Tracking System) keyword match score between
/// a target job description and the tailored resume.
/// </summary>
public static class AtsScorer
{
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "and", "or", "but", "if", "while", "with", "at", "by", "for",
        "of", "on", "to", "in", "out", "over", "under", "again", "further", "then",
        "once", "here", "there", "when", "where", "why", "how", "all", "any", "both",
        "each", "few", "more", "most", "other", "some", "such", "no", "nor", "not",
        "only", "own", "same", "so", "than", "too", "very", "can", "will", "just",
        "should", "now", "job", "work", "role", "team", "years", "year", "candidate",
        "experience", "ability", "skills", "required", "preferred", "responsibilities",
        "qualifications", "description", "opportunity", "company", "location", "apply",
        "status", "equal", "employment", "benefits", "salary", "including", "across",
        "proven", "demonstrated", "looking", "join", "working", "degree", "bachelor", "master"
    };

    // Well-known industry technical keywords to prioritize in ATS matching
    private static readonly HashSet<string> TechDictionary = new(StringComparer.OrdinalIgnoreCase)
    {
        // Programming Languages
        "C#", "Python", "Java", "JavaScript", "TypeScript", "C++", "C", "Go", "Golang", "Rust",
        "Kotlin", "Scala", "Ruby", "Swift", "Objective-C", "PHP", "Bash", "PowerShell",
        "T-SQL", "PL/SQL", "R", "Dart",
        // .NET / C# Ecosystem
        ".NET", ".NET Core", "ASP.NET", "ASP.NET Core", "Web API", "Entity Framework", "EF Core",
        "LINQ", "WPF", "WCF", "Blazor", "SignalR",
        // Web / Frontend
        "React", "React Native", "Redux", "Angular", "NgRx", "Vue", "Node.js", "Next.js",
        "Express", "HTML5", "CSS3", "Tailwind", "Bootstrap", "Webpack", "Vite", "jQuery",
        // Backend / Frameworks
        "GraphQL", "gRPC", "Spring Boot", "Spring", "Django", "Flask", "FastAPI",
        "Ruby on Rails", "REST", "RESTful", "REST APIs", "Microservices",
        // Databases
        "SQL", "SQL Server", "PostgreSQL", "MySQL", "Oracle", "MongoDB", "Cosmos DB", "Redis",
        "DynamoDB", "Elasticsearch", "Aurora", "Cassandra", "Neo4j", "ClickHouse",
        "Memcached", "CouchDB", "Snowflake", "Redshift", "BigQuery", "Firebase", "SQLite",
        // Cloud — AWS
        "AWS", "Amazon EC2", "Amazon S3", "AWS Lambda", "AWS ECS", "AWS EKS", "AWS Fargate",
        "AWS CDK", "CloudFormation", "Amazon SQS", "AWS SNS", "AWS RDS", "CloudWatch",
        "AWS IAM", "AWS VPC", "Route 53", "API Gateway", "AWS Glue", "AWS Kinesis",
        "Step Functions", "Secrets Manager", "CodeBuild", "CodeDeploy", "Elastic Beanstalk", "Cognito",
        // Cloud — Azure
        "Azure", "Azure DevOps", "Azure AD", "Azure Service Bus", "Azure Functions", "AKS",
        "Application Insights", "Azure Boards",
        // Cloud — GCP
        "GCP", "Google Cloud",
        // Containers / DevOps
        "Docker", "Kubernetes", "K8s", "Terraform", "Ansible", "Helm", "Pulumi",
        "Jenkins", "CircleCI", "GitOps", "GitHub Actions", "GitLab", "GitHub",
        "CI/CD", "Pipelines", "IIS", "Nginx", "ArgoCD",
        // Messaging / Streaming
        "Kafka", "RabbitMQ", "ActiveMQ", "Apache Spark", "Apache Flink", "CQRS", "Event-Driven",
        // Security / Auth
        "OAuth", "OAuth2", "OAuth 2.0", "JWT", "SAML", "SAML 2.0", "Azure AD", "Active Directory",
        "RBAC", "SSO",
        // Testing
        "NUnit", "xUnit", "MSTest", "Jest", "Jasmine", "Karma", "Selenium", "Cypress",
        "Postman", "Swagger", "OpenAPI", "TDD", "BDD", "SonarQube", "Playwright", "Moq",
        // AI / ML
        "AI", "ML", "Machine Learning", "LLM", "RAG", "Retrieval-Augmented Generation",
        "PyTorch", "TensorFlow", "Hugging Face", "OpenAI", "SageMaker",
        "Embeddings", "Vector Database", "Prompt Engineering", "Fine-Tuning",
        "Ollama", "OllamaSharp", "LangChain", "Local LLMs",
        // Monitoring / Observability
        "Prometheus", "Grafana", "Datadog", "DataDog", "OpenTelemetry", "AWS X-Ray",
        "Splunk", "ELK Stack", "New Relic", "PagerDuty",
        // Architecture / Design
        "Serverless", "Service Mesh", "Istio", "Clean Architecture", "SOLID",
        "Dependency Injection", "Repository Pattern", "Design Patterns", "MVVM",
        "Domain-Driven Design", "DDD", "Saga Pattern",
        // Methodologies
        "Agile", "Scrum", "Kanban", "DevOps", "SRE", "SDLC", "Sprint Planning",
        // Project Management
        "Jira", "Confluence", "ServiceNow", "Azure Boards",
        // Mobile
        "iOS", "iOS SDK", "UIKit", "SwiftUI", "Combine", "Xcode", "CocoaPods", "CoreData",
        "Android", "Flutter", "React Native",
        // Data Engineering
        "ETL", "Apache Airflow", "dbt", "Databricks", "Data Pipeline",
        // Misc
        "SDK", "API",
    };

    /// <summary>
    /// Computes the ATS score between a job description and the tailored resume.
    /// </summary>
    public static AtsScoreResult ScoreResume(string jobDescription, ResumeModel resume)
    {
        string resumeText = ExtractFullResumeText(resume);
        return CalculateScore(jobDescription, resumeText);
    }

    /// <summary>
    /// Computes the ATS score between a job description and raw resume text (Markdown or plain text).
    /// </summary>
    public static AtsScoreResult CalculateScore(string jobDescription, string resumeText)
    {
        var targetKeywords = ExtractTargetKeywords(jobDescription);
        if (targetKeywords.Count == 0)
        {
            return new AtsScoreResult(100, [], [], "N/A");
        }

        var matched = new List<string>();
        var missing = new List<string>();

        foreach (var keyword in targetKeywords)
        {
            if (ContainsKeyword(resumeText, keyword))
                matched.Add(keyword);
            else
                missing.Add(keyword);
        }

        int score = (int)Math.Round((double)matched.Count / targetKeywords.Count * 100);
        score = Math.Clamp(score, 0, 100);

        string rating = score switch
        {
            >= 90 => "Excellent (90%+ match)",
            >= 80 => "Strong Match (80-89%)",
            >= 70 => "Good Match (70-79%)",
            >= 60 => "Moderate Match (60-69%)",
            _     => "Needs Improvement (<60%)"
        };

        return new AtsScoreResult(score, matched, missing, rating);
    }

    private static List<string> ExtractTargetKeywords(string text)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Match known high-value industry tech keywords from dictionary
        foreach (var tech in TechDictionary)
        {
            if (ContainsKeyword(text, tech))
                found.Add(tech);
        }

        return found.OrderBy(x => x).ToList();
    }

    private static bool ContainsKeyword(string source, string keyword)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(keyword))
            return false;

        // Special handling for keywords with symbols like C#, .NET, C++, etc.
        string pattern = keyword switch
        {
            "C#"           => @"(?i)(?:^|[\s,;/\(])C#(?=[\s,;/\)]|$)",
            ".NET"         => @"(?i)(?:^|[\s,;/\(])\.NET(?=[\s,;/\)]|$)",
            ".NET Core"    => @"(?i)\.NET\s+Core",
            "ASP.NET"      => @"(?i)ASP\.NET",
            "ASP.NET Core" => @"(?i)ASP\.NET\s+Core",
            "C++"          => @"(?i)(?:^|[\s,;/\(])C\+\+(?=[\s,;/\)]|$)",
            "CI/CD"        => @"(?i)CI/CD",
            _              => $@"(?i)\b{Regex.Escape(keyword)}\b"
        };

        return Regex.IsMatch(source, pattern);
    }

    private static string ExtractFullResumeText(ResumeModel r)
    {
        var parts = new List<string> { r.Name };

        parts.AddRange(r.Summary);

        foreach (var s in r.Skills)
        {
            parts.Add(s.Category);
            parts.AddRange(s.Items);
        }

        foreach (var exp in r.Experience)
        {
            parts.Add(exp.Company);
            parts.Add(exp.Title);
            parts.AddRange(exp.Bullets);
            if (!string.IsNullOrWhiteSpace(exp.Environment))
                parts.Add(exp.Environment);
        }

        foreach (var proj in r.Projects)
        {
            parts.Add(proj.Name);
            parts.AddRange(proj.Bullets);
        }

        foreach (var edu in r.Education)
        {
            parts.Add(edu.School);
            parts.Add(edu.Degree);
        }

        parts.AddRange(r.Certifications);
        parts.AddRange(r.Honors);

        return string.Join(" ", parts);
    }
}
