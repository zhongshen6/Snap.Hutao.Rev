// Copyright (c) DGP Studio. All rights reserved.
// Licensed under the MIT license.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Snap.Hutao.SourceGeneration.Extension;
using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;
using static Snap.Hutao.SourceGeneration.Primitive.FastSyntaxFactory;

namespace Snap.Hutao.SourceGeneration.Automation;

[Generator(LanguageNames.CSharp)]
internal sealed class SaltConstantGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        context.RegisterPostInitializationOutput(Generate);
    }

    private static void Generate(IncrementalGeneratorPostInitializationContext context)
    {
        try
        {
            // Use the same salt archive endpoint as Snap.Hutao.Remastered.
            const string Url = "https://internal.snapgenshin.cn/Archive/Salt/Latest";
            // Bound the build-time request so an unavailable service cannot stall compilation indefinitely.
            using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(20) };
            using JsonDocument document = JsonDocument.Parse(client.GetStringAsync(Url).GetAwaiter().GetResult());
            JsonElement response = document.RootElement;
            if (response.GetProperty("retcode").GetInt32() != 0)
            {
                throw new InvalidOperationException("The salt archive returned an unsuccessful response.");
            }

            JsonElement data = response.GetProperty("data");
            string[] names = ["CNVersion", "CNK2", "CNLK2", "OSVersion", "OSK2", "OSLK2"];
            // Reject incomplete responses instead of building an app with unusable signing constants.
            FieldDeclarationSyntax[] fields = names.Select(name => CreateField(name, data.GetProperty(name).GetString())).ToArray();
            CompilationUnitSyntax syntax = CompilationUnit()
                .WithMembers(SingletonList<MemberDeclarationSyntax>(FileScopedNamespaceDeclaration("Snap.Hutao.Web.Hoyolab")
                    .WithLeadingTrivia(NullableEnableTriviaList)
                    .WithMembers(SingletonList<MemberDeclarationSyntax>(ClassDeclaration("SaltConstants")
                        .WithModifiers(InternalStaticTokenList)
                        .WithMembers(List<MemberDeclarationSyntax>(fields))))))
                .NormalizeWhitespace();

            context.AddSource("SaltConstants.g.cs", syntax.ToFullStringWithHeader());
        }
        catch (Exception ex)
        {
            // Emit a readable compiler error rather than treating exception text as C# source.
            context.AddSource("SaltConstants.g.cs", $"#error Failed to fetch salt constants: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
        }
    }

    private static FieldDeclarationSyntax CreateField(string name, string? value)
    {
        if (value is null || string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"The salt archive returned an empty {name}.");
        }

        return FieldDeclaration(VariableDeclaration(StringType)
            .WithVariables(SingletonSeparatedList(VariableDeclarator(name)
                .WithInitializer(EqualsValueClause(StringLiteralExpression(value))))))
            .WithModifiers(PublicConstTokenList);
    }
}
