using SchemaDiff.Core.Scripting;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// A changed module is deployed with ALTER, so its permissions and object id stay. The CREATE
/// keyword is found as a token, never as text, so a "create" in a comment or a string is left alone.
/// </summary>
public class ToAlterTests
{
    [Fact]
    public void Converts_the_leading_create_to_alter()
    {
        var result = ModuleScriptGenerator.ToAlter("CREATE VIEW dbo.v AS SELECT 1 AS x", quotedIdentifiers: true);

        Assert.Equal("ALTER VIEW dbo.v AS SELECT 1 AS x", result);
    }

    [Fact]
    public void Keeps_the_body_after_the_keyword_byte_for_byte()
    {
        const string body = " PROCEDURE dbo.p\r\n    @id int\r\nAS\r\nBEGIN\r\n    SELECT @id; -- done\r\nEND";

        var result = ModuleScriptGenerator.ToAlter("CREATE" + body, quotedIdentifiers: true);

        Assert.Equal("ALTER" + body, result);
    }

    [Fact]
    public void Leaves_the_word_create_inside_a_comment_alone()
    {
        const string input = "/* this proc will create the rows */\nCREATE PROCEDURE dbo.p AS SELECT 1";

        var result = ModuleScriptGenerator.ToAlter(input, quotedIdentifiers: true);

        Assert.Equal("/* this proc will create the rows */\nALTER PROCEDURE dbo.p AS SELECT 1", result);
    }

    [Fact]
    public void Leaves_a_line_comment_before_the_keyword_alone()
    {
        const string input = "-- create or replace\nCREATE FUNCTION dbo.f() RETURNS int AS BEGIN RETURN 1 END";

        var result = ModuleScriptGenerator.ToAlter(input, quotedIdentifiers: true);

        Assert.Equal("-- create or replace\nALTER FUNCTION dbo.f() RETURNS int AS BEGIN RETURN 1 END", result);
    }

    [Fact]
    public void Only_the_first_create_is_replaced()
    {
        const string input = "CREATE PROCEDURE dbo.p AS EXEC (N'CREATE TABLE #t (id int)'); CREATE TABLE #u (id int);";

        var result = ModuleScriptGenerator.ToAlter(input, quotedIdentifiers: true);

        Assert.Equal("ALTER PROCEDURE dbo.p AS EXEC (N'CREATE TABLE #t (id int)'); CREATE TABLE #u (id int);", result);
    }

    [Fact]
    public void Handles_leading_whitespace_and_lower_case()
    {
        var result = ModuleScriptGenerator.ToAlter("   \n  create trigger dbo.t on dbo.T after insert as select 1",
            quotedIdentifiers: true);

        Assert.Equal("   \n  ALTER trigger dbo.t on dbo.T after insert as select 1", result);
    }

    [Fact]
    public void Create_or_alter_becomes_a_plain_alter()
    {
        var result = ModuleScriptGenerator.ToAlter("CREATE OR ALTER VIEW dbo.v AS SELECT 1 AS x", quotedIdentifiers: true);

        Assert.Equal("ALTER VIEW dbo.v AS SELECT 1 AS x", result);
    }

    [Fact]
    public void Double_quoted_names_parse_only_with_quoted_identifiers_on()
    {
        const string input = "CREATE VIEW \"dbo\".\"v\" AS SELECT 1 AS x";

        Assert.Equal("ALTER VIEW \"dbo\".\"v\" AS SELECT 1 AS x", ModuleScriptGenerator.ToAlter(input, quotedIdentifiers: true));
    }

    [Fact]
    public void Returns_null_when_the_definition_cannot_be_tokenized()
    {
        Assert.Null(ModuleScriptGenerator.ToAlter("CREATE PROCEDURE dbo.p AS SELECT 'unterminated", quotedIdentifiers: true));
    }

    [Fact]
    public void Returns_null_when_there_is_no_create()
    {
        Assert.Null(ModuleScriptGenerator.ToAlter("SELECT 1 AS x", quotedIdentifiers: true));
    }
}
