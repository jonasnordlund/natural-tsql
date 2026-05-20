using System;
using System.Collections.Generic;
using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace NaturalTsql
{
    /// <summary>
    /// AST Visitor to map out permitted vs unpermitted statements.
    /// </summary>
    class SelectOnlyVisitor : TSqlFragmentVisitor
    {
        public bool ContainsSelectStatements { get; private set; } = false;
        public bool HasDestructiveStatements { get; private set; } = false;

        public override void Visit(SelectStatement node)
        {
            // Check if it is a SELECT INTO target (which creates and writes into tables)
            if (node.Into != null)
            {
                HasDestructiveStatements = true;
            }
            else
            {
                ContainsSelectStatements = true;
            }
            base.Visit(node);
        }

        // Intercept generic SQL statements that modify schema, access context, or mutate blocks
        public override void Visit(TSqlStatement node)
        {
            if (node is not SelectStatement &&          // SELECT statements are the only read-only statements we allow
                node is not BeginEndBlockStatement &&   // BEGIN...END blocks are safe for control flow and grouping statements
                node is not UseStatement &&             // USE statements are safe for context switching
                node is not DeclareVariableStatement && // Variable declarations e.g. DECLARE @g geography
                node is not SetVariableStatement &&     // Variable assignments e.g. SET @g = ...
                node is not SetCommandStatement &&      // Allows configuration flags like SET NOCOUNT ON
                node is not IfStatement &&              // Safe control flow structures
                node is not WhileStatement)             // Safe looping structures
            {
                // Any mutation statement (UpdateStatement, DeleteStatement, DropTableStatement, etc.) drops into here.
                HasDestructiveStatements = true;
            }
            base.Visit(node);
        }
    }
}
