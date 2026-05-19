# natural-tsql

Query SQL Server with natural language by automatically fetching table schema metadata into a terse token-saving system prompt.

The translation from natural language to T-SQL will be performed by an appropriate LLM supplied by OpenRouter.

This utility supports a "non-destructive mode" that allows only `SELECT` query generation by verifying the generated queries against Microsoft's official T-SQL parser using Abstract Syntax Trees.

## Execution pipeline

The execution pipeline in short:

1. **Extract Database Schema**

   Connect to SQL Server using the provided connection string. Query system catalogs (`sys.tables`, `sys.columns`, etc.) to extract a token-efficient mapping of the schema, complete with column data types, primary keys, foreign keys, and extended property descriptions.

2. **Construct the Contextual Prompt**

   Inject the compressed schema definition along with your user's natural language request into a heavily constrained System Prompt. This is shipped out to OpenRouter via an authenticated HTTP client.

3. **Enforce Safety Parsing**

   If non-destructive mode is active, feed the resulting SQL output from the LLM into the `ScriptDom` Abstract Syntax Tree (AST) parser. Walk the tree to ensure no structural modifications or mutations are present.

4. **Emit Result**

   If validation passes, flush the raw SQL string straight to `stdout`. If validation or compilation fails, route structured error messages strictly to `stderr` to avoid polluting the terminal pipeline.

## Token-optimized system prompt

Sample system prompt excerpt for maximum information density:

```
T:Orders [Tracks customer purchases and tracking details]
 C:OrderID int(4) PK
 C:CustomerID int(4) FK->Customers [Links to corporate account profiles]
 C:OrderDate datetime(8) [Timestamp when order crossed authorization check]
 C:TotalAmount decimal(9)
```

Special care is taken to support:

* **Explicit relationship signatures**

  By explicitly declaring `PK` and `FK->TargetTable`, the LLM doesn't have to guess how to join ambiguous keys (e.g., matching a `CompanyID` column to a `Vendor` table primary key).

* **Inline context preservation**

  Passing table-level and column-level system descriptions directly adjacent to the variable properties gives the LLM precise domain definitions (e.g., knowing that `Status = 3` represents "Shipped").

* **Spatial queries**

  Spatial queries are supported by collecting additional SRID for any columns of type `geography` to provide the context required for e.g. `STDistance`.

## Usage

`natural-sql --connection "Server=myServerAddress;Database=myDataBase;Trusted_Connection=True;" --prompt "Get all subscribers consuming more than 50 kW of power." --select-only --model "google/gemini-3.5-flash"`

The OpenRouter API key should be set in the environment variable `OPENROUTER_API_KEY`.
