using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using NaturalTsql;
using System.CommandLine;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

class Program
{
    static async Task<int> Main(string[] args)
    {
        // Define CLI Arguments and Options
        var connectionStringOption = new Option<string>("--connection", "-c") { Description = "The SQL Server connection string.", Required = true };
        var promptOption = new Option<string>("--prompt", "-p") { Description = "The natural language prompt describing the query you want.", Required = true };
        var selectOnlyOption = new Option<bool>("--select-only", "-s") { Description = "Enforce a non-destructive mode that strictly blocks non-SELECT statements.", Required = false, DefaultValueFactory = parseResult => false };
        var modelOption = new Option<string>("--model", "-m") { Description = "The OpenRouter Model ID to target.", Required = false, DefaultValueFactory = parseResult => "meta-llama/llama-3.3-70b-instruct" };
        var rootCommand = new RootCommand("Translate natural language into secure T-SQL queries via OpenRouter LLMs.");
        rootCommand.Options.Add(connectionStringOption);
        rootCommand.Options.Add(promptOption);
        rootCommand.Options.Add(selectOnlyOption);
        rootCommand.Options.Add(modelOption);

        rootCommand.SetAction(parseResult =>
        {
            string connectionString = parseResult.GetRequiredValue(connectionStringOption);
            string prompt = parseResult.GetRequiredValue(promptOption);
            bool selectOnly = parseResult.GetValue(selectOnlyOption);
            string model = parseResult.GetValue(modelOption)!;
            return ExecuteTranslationAsync(connectionString, prompt, selectOnly, model);
        });

        ParseResult parseResult = rootCommand.Parse(args);
        return await parseResult.InvokeAsync();
    }

    private static async Task ExecuteTranslationAsync(string connectionString, string prompt, bool selectOnly, string model)
    {
        string? apiKey = Environment.GetEnvironmentVariable("OPENROUTER_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            Console.Error.WriteLine("Error: The OPENROUTER_API_KEY environment variable is not set.");
            Environment.Exit(1);
        }

        try
        {
            // 1. Fetch metadata context from DB
            string schemaContext = await FetchDatabaseSchemaAsync(connectionString);

            // 2. Generate the query via OpenRouter
            string rawSql = await GenerateSqlFromLlmAsync(apiKey, model, schemaContext, prompt);

            // 3. Clean up the response text (remove LLM markdown wrapping if present)
            string cleanedSql = CleanLlmResponse(rawSql);

            // 4. Validate output if non-destructive mode is enforced
            if (selectOnly)
            {
                var validationErrors = ValidateSelectOnly(cleanedSql);
                if (validationErrors.Count > 0)
                {
                    Console.Error.WriteLine("Security Violation: Generated SQL failed non-destructive validation rules:");
                    foreach (var err in validationErrors)
                    {
                        Console.Error.WriteLine($" - {err}");
                    }
                    Environment.Exit(2);
                }
            }

            // 5. Output pure SQL directly to stdout
            Console.Out.Write(cleanedSql);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Execution Error: {ex.Message}");
            Environment.Exit(3);
        }
    }

    private static async Task<string> FetchDatabaseSchemaAsync(string connectionString)
    {
        // This query extracts table and column configurations alongside primary keys,
        // foreign keys, and description extended properties ('MS_Description').
        const string metadataQuery = @"
    SELECT 
        t.name AS TableName,
        td.value AS TableDescription,
        c.name AS ColumnName,
        ty.name AS ColumnType,
        CASE WHEN c.max_length = -1 THEN 'max' ELSE CAST(c.max_length AS VARCHAR(10)) END AS MaxLength,
        cd.value AS ColumnDescription,
        ISNULL((SELECT 1 FROM sys.index_columns ic JOIN sys.indexes i ON ic.object_id = i.object_id AND ic.index_id = i.index_id WHERE ic.object_id = t.object_id AND ic.column_id = c.column_id AND i.is_primary_key = 1), 0) AS IsPK,
        ISNULL((SELECT TOP 1 rk.name FROM sys.foreign_key_columns fkc JOIN sys.tables rk ON fkc.referenced_object_id = rk.object_id WHERE fkc.parent_object_id = t.object_id AND fkc.parent_column_id = c.column_id), '') AS TargetFK,
        CASE 
            WHEN ty.name = 'geography' THEN 4326 
            WHEN ty.name = 'geometry' THEN 0 
            ELSE NULL 
        END AS SpatialSRID
    FROM sys.tables t
    INNER JOIN sys.columns c ON t.object_id = c.object_id
    INNER JOIN sys.types ty ON c.user_type_id = ty.user_type_id
    LEFT JOIN sys.extended_properties td ON td.major_id = t.object_id AND td.minor_id = 0 AND td.name = 'MS_Description'
    LEFT JOIN sys.extended_properties cd ON cd.major_id = c.object_id AND cd.minor_id = c.column_id AND cd.name = 'MS_Description'
    WHERE t.is_ms_shipped = 0 AND ty.name <> 'sysname'
    ORDER BY t.name, c.column_id;";

        using var connection = new SqlConnection(connectionString);
        using var command = new SqlCommand(metadataQuery, connection);
        await connection.OpenAsync();

        using var reader = await command.ExecuteReaderAsync();
        var sb = new StringBuilder();
        string currentTable = string.Empty;

        while (await reader.ReadAsync())
        {
            string tableName = reader.GetString(0);
            string tableDesc = reader.IsDBNull(1) ? "" : reader.GetValue(1).ToString()!;
            string columnName = reader.GetString(2);
            string columnType = reader.GetString(3);
            string maxLength = reader.GetString(4);
            string columnDesc = reader.IsDBNull(5) ? "" : reader.GetValue(5).ToString()!;
            bool isPk = reader.GetInt32(6) == 1;
            string targetFk = reader.GetString(7);

            if (tableName != currentTable)
            {
                currentTable = tableName;
                sb.AppendLine($"\nT:{currentTable}{(string.IsNullOrEmpty(tableDesc) ? "" : $" [{tableDesc}]")}");
            }

            sb.Append($" C:{columnName} {columnType}({maxLength})");
            if (isPk) sb.Append(" PK");
            if (!string.IsNullOrEmpty(targetFk)) sb.Append($" FK->{targetFk}");
            if (!string.IsNullOrEmpty(columnDesc)) sb.Append($" [{columnDesc}]");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static async Task<string> GenerateSqlFromLlmAsync(string apiKey, string model, string schemaContext, string prompt)
    {
        using var httpClient = new HttpClient();
        httpClient.BaseAddress = new Uri("https://openrouter.ai/api/v1/");
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        httpClient.DefaultRequestHeaders.Add("HTTP-Referer", "https://github.com/jonasnordlund/natural-tsql");

        var systemPrompt = new StringBuilder();
        systemPrompt.AppendLine("You are an expert T-SQL translation engine for SQL Server.");
        systemPrompt.AppendLine("Respond strictly with a single valid T-SQL script query. Do not wrap code in markdown blocks, and provide no introduction or notes.");
        systemPrompt.AppendLine("Use the following schema metadata context to build your queries correctly:");
        systemPrompt.AppendLine(schemaContext);

        var requestBody = new
        {
            model = model,
            messages = new[]
            {
                new { role = "system", content = systemPrompt.ToString() },
                new { role = "user", content = $"Translate the following request into a SQL Server query: {prompt}" }
            },
            temperature = 0.1
        };

        var response = await httpClient.PostAsJsonAsync("chat/completions", requestBody);
        response.EnsureSuccessStatusCode();

        var jsonResult = await response.Content.ReadFromJsonAsync<JsonElement>();
        string? resultText = jsonResult.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();

        return resultText ?? string.Empty;
    }

    private static string CleanLlmResponse(string response)
    {
        if (string.IsNullOrWhiteSpace(response)) return string.Empty;

        string cleaned = response.Trim();

        // Regular expression that captures any text trapped between ```sql and ```
        // It gracefully handles case-insensitivity (SQL vs sql) and optional trailing spaces/newlines.
        var match = Regex.Match(cleaned, @"^```sql\s*(.*?)\s*```$", RegexOptions.IgnoreCase | RegexOptions.Singleline);

        if (match.Success)
        {
            // Return only the inner SQL group, cleanly trimmed
            return match.Groups[1].Value.Trim();
        }

        // Fallback: If the LLM used generic ``` instead of ```sql
        var genericMatch = Regex.Match(cleaned, @"^```\s*(.*?)\s*```$", RegexOptions.Singleline);
        if (genericMatch.Success)
        {
            return genericMatch.Groups[1].Value.Trim();
        }

        // If no markdown fencing was found at all, return the original trimmed response
        return cleaned;
    }

    private static List<string> ValidateSelectOnly(string sql)
    {
        var errors = new List<string>();
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        using var reader = new StringReader(sql);

        var fragment = parser.Parse(reader, out var parseErrors);
        if (parseErrors != null && parseErrors.Count > 0)
        {
            errors.Add("The generated script contains syntax errors preventing reliable safety validation.");
            foreach (var err in parseErrors)
            {
                errors.Add($"Line {err.Line}: {err.Message}");
            }
            return errors;
        }

        // Initialize our custom AST visitor to search for prohibited structural shifts
        var visitor = new SelectOnlyVisitor();
        fragment.Accept(visitor);

        if (!visitor.ContainsSelectStatements)
        {
            errors.Add("The output does not contain any executable SELECT queries.");
        }
        if (visitor.HasDestructiveStatements)
        {
            errors.Add("Destructive or structural manipulation operations (INSERT, UPDATE, DELETE, DROP, ALTER, EXECUTE, etc.) were discovered inside the script.");
        }

        return errors;
    }
}
