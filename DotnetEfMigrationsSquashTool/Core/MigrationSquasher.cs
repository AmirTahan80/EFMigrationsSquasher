using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Text;
using System.Text.RegularExpressions;
using EfMigrationSquasher.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

public class MigrationSquasher
{

    private readonly string _projectPath;
    private readonly string _contextName;
    private readonly string _migrationsFolder;
    private readonly string _projectDirectory;

    public MigrationSquasher(string projectPath, string contextName, string migrationsFolder)
    {
        _projectPath = Path.GetFullPath(projectPath);
        _contextName = contextName;
        _projectDirectory = Path.GetDirectoryName(_projectPath)!;
        _migrationsFolder = Path.GetFullPath(migrationsFolder);
    }

    public async Task PreviewSquashAsync(string? newMigrationName, bool optimize = false)
    {
        var migrations = GetExistingMigrationFiles();
        if (migrations.Count == 0)
        {
            throw new InvalidOperationException("No migrations found to squash.");
        }

        ValidateInputs(migrations);
        Console.WriteLine($"📋 Found {migrations.Count} existing migrations:");
        foreach (var migration in migrations)
        {
            Console.WriteLine($"  • {Path.GetFileNameWithoutExtension(migration)}");
        }

        bool isMergeIntoLast = string.IsNullOrWhiteSpace(newMigrationName);
        if (isMergeIntoLast)
        {
            var lastMigration = Path.GetFileNameWithoutExtension(migrations.Last());
            Console.WriteLine($"\n🎯 Target: Merge all migrations into LAST migration '{lastMigration}'");
            Console.WriteLine("   (Preserves the last ID; only fully migrated or already consolidated databases can skip the merged Up.)");
        }
        else
        {
            Console.WriteLine($"\n🎯 Target: Create new migration '{newMigrationName}'");
        }

        Console.WriteLine($"📁 Migrations folder: {_migrationsFolder}");

        var filesToRemove = GetFilesToRemove(newMigrationName);
        Console.WriteLine($"\n📄 Files that would be removed ({filesToRemove.Count}):");
        foreach (var file in filesToRemove)
        {
            Console.WriteLine($"  • {Path.GetFileName(file)}");
        }

        if (optimize && migrations.Count > 0)
        {
            var parsedMigrations = new List<ParsedMigration>();
            foreach (var file in migrations)
            {
                var code = await File.ReadAllTextAsync(file);
                parsedMigrations.Add(MigrationParser.ParseMigration(code, file));
            }
            var optResult = OperationOptimizer.Optimize(parsedMigrations);
            PrintOptimizationReport(optResult);
        }

        Console.WriteLine("\n💡 To actually perform the squash, run without --dry-run");
        Console.WriteLine("⚠️  Make sure to backup your project first!");
        await Task.CompletedTask;
    }

    public async Task SquashMigrationsAsync(string? migrationName, bool optimize = false)
    {
        try
        {
            Console.WriteLine("🚀 Starting migration squash process...");
            Console.WriteLine();

            // Step 1: Validate migrations exist
            var migrationFiles = GetExistingMigrationFiles();
            if (migrationFiles.Count == 0)
            {
                throw new InvalidOperationException("No migrations found to squash.");
            }

            Console.WriteLine($"📋 Found {migrationFiles.Count} migrations to squash");

            bool isMergeIntoLast = string.IsNullOrWhiteSpace(migrationName);

            // Validate all input before changing anything.
            var parsedSnapshot = ValidateInputs(migrationFiles);
            var efCoreVersion = parsedSnapshot.EfCoreVersion!;
            var migrationNamespace = parsedSnapshot.Namespace!;

            Console.WriteLine($"📦 EF Core product version: {efCoreVersion}");

            // Step 4: Parse all migrations with Roslyn AST
            var parsedMigrations = new List<ParsedMigration>();
            foreach (var file in migrationFiles)
            {
                var code = await File.ReadAllTextAsync(file);
                var parsed = MigrationParser.ParseMigration(code, file);
                parsedMigrations.Add(parsed);
                Console.WriteLine($"  📄 Parsed: {Path.GetFileNameWithoutExtension(file)}");
            }

            if (optimize)
                throw new InvalidOperationException("Optimization is preview-only. Use --optimize --dry-run. Pruning may invalidate Down or custom SQL.");

            // Prepare consolidated migration and history guidance before touching files.
            string targetMigrationId;
            string targetClassName;

            if (isMergeIntoLast)
            {
                var lastMigration = parsedMigrations.Last();
                targetMigrationId = lastMigration.MigrationId;
                targetClassName = lastMigration.ClassName;
                Console.WriteLine($"📝 Merging all migrations into last migration: {targetMigrationId}");
            }
            else
            {
                var timestamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                targetMigrationId = $"{timestamp}_{migrationName}";
                targetClassName = migrationName!;
                Console.WriteLine($"📝 Creating consolidated migration: {migrationName}");
            }

            var (migrationContent, designerContent) = GenerateMigrationAndDesigner(
                targetClassName,
                targetMigrationId,
                parsedMigrations,
                parsedSnapshot,
                efCoreVersion,
                migrationNamespace);

            var migrationFile = Path.Combine(_migrationsFolder, $"{targetMigrationId}.cs");
            var designerFile = Path.Combine(_migrationsFolder, $"{targetMigrationId}.Designer.cs");
            var scriptFile = Path.Combine(_migrationsFolder, "UpdateExistingDatabases.sql");
            if (!isMergeIntoLast && (File.Exists(migrationFile) || File.Exists(designerFile)))
                throw new InvalidOperationException("Target migration files already exist.");
            ValidateSyntax(migrationContent, migrationFile);
            ValidateSyntax(designerContent, designerFile);

            var historyScript = BuildHistoryScript(targetMigrationId,
                parsedMigrations.Select(m => m.MigrationId).ToList(), isMergeIntoLast, efCoreVersion);
            var backupFolder = await CreateBackupAsync();
            var outputs = new Dictionary<string, string>
            {
                [migrationFile] = migrationContent,
                [designerFile] = designerContent,
                [scriptFile] = historyScript
            };
            var staged = new Dictionary<string, string>();
            try
            {
                foreach (var (path, content) in outputs)
                {
                    var stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    staged[path] = stage;
                    await File.WriteAllTextAsync(stage, content);
                }
                foreach (var (path, stage) in staged)
                    File.Move(stage, path, overwrite: true);
                RemoveOldMigrations(migrationName, migrationFiles);
            }
            catch
            {
                // Restore exactly the backed-up files, and remove newly created outputs.
                foreach (var path in outputs.Keys)
                {
                    if (!File.Exists(Path.Combine(backupFolder, Path.GetFileName(path) + ".bak")))
                        File.Delete(path);
                }
                foreach (var backup in Directory.GetFiles(backupFolder, "*.bak"))
                    File.Copy(backup, Path.Combine(_migrationsFolder,
                        Path.GetFileNameWithoutExtension(backup)), overwrite: true);
                throw;
            }
            finally
            {
                foreach (var stage in staged.Values)
                    File.Delete(stage);
            }
            Console.WriteLine();
            Console.WriteLine("✅ Migration squash completed successfully!");
            Console.WriteLine();
            Console.WriteLine("📋 Next steps:");
            if (isMergeIntoLast)
            {
                Console.WriteLine("1. Review the merged migration");
                Console.WriteLine("2. Verify the previous last migration is recorded before applying future migrations; do not upgrade a partially migrated database.");
                Console.WriteLine("3. Review the generated SQL guard on a disposable database; rolling back the consolidated migration may undo the entire chain.");
            }
            else
            {
                Console.WriteLine("1. Review the generated consolidated migration");
                Console.WriteLine("2. Use the generated preview-only history guard on a disposable copy of a fully migrated database before any manual reconciliation.");
                Console.WriteLine("3. Test thoroughly before deploying to production");
            }
            Console.WriteLine();
            Console.WriteLine($"📄 SQL script generated: {Path.Combine(_migrationsFolder, "UpdateExistingDatabases.sql")}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"❌ Error during migration squash: {ex.Message}");
            Console.WriteLine("🔄 Restore from backup if needed");
            throw;
        }
    }

    public List<string> GetExistingMigrationFiles()
    {
        if (!Directory.Exists(_migrationsFolder))
            return new List<string>();

        return Directory.GetFiles(_migrationsFolder, "*.cs")
            .Where(f => !f.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase))
            .Where(f => !f.EndsWith("ModelSnapshot.cs", StringComparison.OrdinalIgnoreCase))
            .Where(f => Regex.IsMatch(Path.GetFileName(f), @"^\d{14}_.*\.cs$"))
            .OrderBy(f => Path.GetFileName(f))
            .ToList();
    }

    public List<string> GetFilesToRemove(string? newMigrationName = null)
    {
        var migrationFiles = GetExistingMigrationFiles();
        var filesToRemove = new List<string>();

        // If merging into last migration, keep the last migration file (it will be overwritten)
        bool isMergeIntoLast = string.IsNullOrWhiteSpace(newMigrationName);
        var filesToProcess = isMergeIntoLast && migrationFiles.Count > 0
            ? migrationFiles.Take(migrationFiles.Count - 1).ToList()
            : migrationFiles;

        foreach (var migrationFile in filesToProcess)
        {
            filesToRemove.Add(migrationFile);

            var dir = Path.GetDirectoryName(migrationFile)!;
            var nameWithoutExt = Path.GetFileNameWithoutExtension(migrationFile);
            var designerFile = Path.Combine(dir, $"{nameWithoutExt}.Designer.cs");

            if (File.Exists(designerFile))
            {
                filesToRemove.Add(designerFile);
            }
        }

        return filesToRemove;
    }

    private async Task<string> CreateBackupAsync()
    {
        var timestamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff") + "_" + Guid.NewGuid().ToString("N")[..8];
        var backupFolder = Path.Combine(_projectDirectory, $"MigrationsBackup_{timestamp}");

        Console.WriteLine($"💾 Creating backup in: {backupFolder}");
        Directory.CreateDirectory(backupFolder);

        foreach (var file in Directory.GetFiles(_migrationsFolder, "*.cs").Concat(Directory.GetFiles(_migrationsFolder, "UpdateExistingDatabases.sql")))
        {
            var fileName = Path.GetFileName(file);
            var backupPath = Path.Combine(backupFolder, $"{fileName}.bak");
            File.Copy(file, backupPath, overwrite: true);
        }

        Console.WriteLine($"✅ Backup created with {Directory.GetFiles(backupFolder).Length} files");
        await Task.CompletedTask;
        return backupFolder;
    }

    // Require an unambiguous, conventional migration folder. Mixed contexts must be split first.
    public ParsedModelSnapshot ValidateInputs(IReadOnlyList<string> migrationFiles)
    {
        if (migrationFiles.Count == 0)
            throw new InvalidOperationException("No migrations found to squash.");
        var snapshots = Directory.GetFiles(_migrationsFolder, "*ModelSnapshot.cs");
        if (snapshots.Length != 1)
            throw new InvalidOperationException("Expected exactly one model snapshot. Use a distinct migration directory for each DbContext.");
        var snapshotSource = File.ReadAllText(snapshots[0]);
        ValidateSyntax(snapshotSource, snapshots[0]);
        var snapshot = MigrationParser.ParseModelSnapshot(snapshotSource);
        if (!ContextMatches(snapshot.DbContextName) || string.IsNullOrWhiteSpace(snapshot.Namespace)
            || string.IsNullOrWhiteSpace(snapshot.EfCoreVersion))
            throw new InvalidOperationException("The snapshot does not identify the requested DbContext, namespace and EF Core version.");
        var snapshotRoot = CSharpSyntaxTree.ParseText(snapshotSource).GetRoot();
        if (!snapshotRoot.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Any(m => m.Identifier.ValueText == "BuildModel" && m.Modifiers.Any(SyntaxKind.OverrideKeyword) && (m.Body != null || m.ExpressionBody != null)))
            throw new InvalidOperationException("The model snapshot has no valid BuildModel override.");

        foreach (var file in migrationFiles)
        {
            var id = Path.GetFileNameWithoutExtension(file);
            var suffix = id[(id.IndexOf('_') + 1)..];
            var source = File.ReadAllText(file);
            ValidateSyntax(source, file);
            var root = CSharpSyntaxTree.ParseText(source).GetRoot();
            var classes = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
                .Where(c => (c.Identifier.ValueText == suffix || c.Identifier.ValueText == "_" + id)
                    && SyntaxFacts.IsValidIdentifier(c.Identifier.ValueText)).ToArray();
            if (classes.Length != 1 || new[] { "Up", "Down" }.Any(name => !classes[0].Members.OfType<MethodDeclarationSyntax>()
                .Any(m => m.Identifier.ValueText == name && m.Modifiers.Any(SyntaxKind.OverrideKeyword)
                    && m.ParameterList.Parameters.Count == 1 && m.ParameterList.Parameters[0].Identifier.ValueText == "migrationBuilder"
                    && (m.Body != null || m.ExpressionBody != null))))
                throw new InvalidOperationException($"Unsupported or incomplete migration class: {id}. Expected conventional Up/Down methods.");
            static bool SameNamespace(SyntaxNode node, string expected) =>
                string.Join(".", node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
                    .Reverse().Select(n => n.Name.ToString())) == expected;

            if (!SameNamespace(classes[0], snapshot.Namespace!) ||
                root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().Count() != 1 ||
                classes[0].Members.Count != 2 ||
                root.DescendantNodes().OfType<UsingDirectiveSyntax>().Any(u => u.Alias != null || u.StaticKeyword.IsKind(SyntaxKind.StaticKeyword)))
                throw new InvalidOperationException($"Unsupported namespace, helper member or import in {id}. Keep the original migrations.");

            string designer = Path.Combine(_migrationsFolder, id + ".Designer.cs");
            if (!File.Exists(designer))
                throw new InvalidOperationException($"Missing designer metadata for {id}.");
            var designerSource = File.ReadAllText(designer);
            ValidateSyntax(designerSource, designer);
            var designerRoot = CSharpSyntaxTree.ParseText(designerSource).GetRoot();
            var matches = designerRoot.DescendantNodes().OfType<ClassDeclarationSyntax>()
                .Where(c => c.Identifier.ValueText == classes[0].Identifier.ValueText).ToArray();
            if (matches.Length != 1 || !SameNamespace(matches[0], snapshot.Namespace!) || matches[0].Members.Any(m => m is not MethodDeclarationSyntax method || method.Identifier.ValueText != "BuildTargetModel"))
                throw new InvalidOperationException($"Designer does not identify migration class {id}.");
            var attrs = matches[0].AttributeLists.SelectMany(l => l.Attributes).ToList();
            var context = attrs.Where(a => a.Name.ToString().Split('.').Last() is "DbContext" or "DbContextAttribute")
                .Select(a => a.ArgumentList?.Arguments.FirstOrDefault()?.Expression as TypeOfExpressionSyntax)
                .Select(a => a?.Type.ToString()).ToArray();
            var migrationIds = attrs.Where(a => a.Name.ToString().Split('.').Last() is "Migration" or "MigrationAttribute")
                .Select(a => a.ArgumentList?.Arguments.FirstOrDefault()?.Expression as LiteralExpressionSyntax)
                .Select(a => a?.Token.ValueText).ToArray();
            bool conflictingQualifiedContext = context.Length == 1 && context[0]?.Contains('.') == true
                && snapshot.DbContextName?.Contains('.') == true
                && context[0]!.Replace("global::", "") != snapshot.DbContextName!.Replace("global::", "");
            if (context.Length != 1 || !ContextMatches(context[0]) || conflictingQualifiedContext || migrationIds.Length != 1 || migrationIds[0] != id)
                throw new InvalidOperationException($"Migration {id} has ambiguous or mismatched DbContext or migration ID. No files changed.");
        }
        return snapshot;
    }

    private bool ContextMatches(string? declared)
    {
        if (string.IsNullOrWhiteSpace(declared)) return false;
        declared = declared.Replace("global::", "");
        var requested = _contextName.Replace("global::", "");
        return declared == requested || (!requested.Contains('.') && declared.Split('.').Last() == requested);
    }

    private static void ValidateSyntax(string source, string path)
    {
        var errors = CSharpSyntaxTree.ParseText(source).GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length > 0)
            throw new InvalidOperationException($"C# syntax errors in {Path.GetFileName(path)}: {errors[0].GetMessage()}");
    }

    private void RemoveOldMigrations(string? newMigrationName, IReadOnlyList<string> originalFiles)
    {
        Console.WriteLine("🗑️  Removing old migration files...");

        var sourceFiles = string.IsNullOrWhiteSpace(newMigrationName)
            ? originalFiles.Take(originalFiles.Count - 1) : originalFiles;
        var filesToRemove = sourceFiles.SelectMany(file => new[] {
            file, Path.Combine(_migrationsFolder, Path.GetFileNameWithoutExtension(file) + ".Designer.cs")
        }).Where(File.Exists).ToList();
        foreach (var file in filesToRemove)
        {
            Console.WriteLine($"   Removing: {Path.GetFileName(file)}");
            File.Delete(file);
        }

        Console.WriteLine($"✅ Removed {filesToRemove.Count} migration files (preserved custom code and snapshots)");
    }

    public (string MigrationContent, string DesignerContent) GenerateMigrationAndDesigner(
        string targetClassName,
        string targetMigrationId,
        List<ParsedMigration> parsedMigrations,
        ParsedModelSnapshot parsedSnapshot,
        string efCoreVersion,
        string migrationNamespace)
    {
        // 1. Build Up method content
        var consolidatedUp = new StringBuilder();
        int stepIndex = 1;
        foreach (var migration in parsedMigrations)
        {
            if (string.IsNullOrWhiteSpace(migration.UpBody))
                continue;

            consolidatedUp.AppendLine($"            // From {migration.MigrationId}");
            if (migration.UpHasReturnStatement)
            {
                // Wrap in local function to prevent early return from terminating entire migration
                consolidatedUp.AppendLine("            {");
                consolidatedUp.AppendLine($"                void Step_{stepIndex}()");
                consolidatedUp.AppendLine("                {");
                consolidatedUp.AppendLine(Indent(migration.UpBody, 20));
                consolidatedUp.AppendLine("                }");
                consolidatedUp.AppendLine($"                Step_{stepIndex}();");
                consolidatedUp.AppendLine("            }");
            }
            else
            {
                consolidatedUp.AppendLine("            {");
                consolidatedUp.AppendLine(Indent(migration.UpBody, 16));
                consolidatedUp.AppendLine("            }");
            }
            consolidatedUp.AppendLine();
            stepIndex++;
        }

        var upBody = consolidatedUp.Length > 0
            ? consolidatedUp.ToString().TrimEnd()
            : "            // No schema commands found in previous migrations.";

        // 2. Build Down method content
        var consolidatedDown = new StringBuilder();
        var hasExplicitDown = parsedMigrations.Any(m => m.HasDownOverride || !string.IsNullOrWhiteSpace(m.DownBody));

        if (hasExplicitDown)
        {
            int downStepIndex = 1;
            // Down methods in reverse chronological order
            foreach (var migration in parsedMigrations.AsEnumerable().Reverse())
            {
                if (string.IsNullOrWhiteSpace(migration.DownBody))
                    continue;

                consolidatedDown.AppendLine($"            // From {migration.MigrationId}");
                if (migration.DownHasReturnStatement)
                {
                    consolidatedDown.AppendLine("            {");
                    consolidatedDown.AppendLine($"                void Step_Down_{downStepIndex}()");
                    consolidatedDown.AppendLine("                {");
                    consolidatedDown.AppendLine(Indent(migration.DownBody, 20));
                    consolidatedDown.AppendLine("                }");
                    consolidatedDown.AppendLine($"                Step_Down_{downStepIndex}();");
                    consolidatedDown.AppendLine("            }");
                }
                else
                {
                    consolidatedDown.AppendLine("            {");
                    consolidatedDown.AppendLine(Indent(migration.DownBody, 16));
                    consolidatedDown.AppendLine("            }");
                }
                consolidatedDown.AppendLine();
                downStepIndex++;
            }
        }
        else
        {
            // Synthesize safe reverse operations from Up
            var nonDropTableOps = new List<string>();
            var dropTableOps = new List<string>();

            foreach (var migration in parsedMigrations.AsEnumerable().Reverse())
            {
                foreach (var op in migration.SynthesizedDownOperations)
                {
                    if (op.IsDropTable)
                    {
                        dropTableOps.Add(op.Code);
                    }
                    else
                    {
                        nonDropTableOps.Add(op.Code);
                    }
                }
            }

            foreach (var op in nonDropTableOps)
            {
                consolidatedDown.AppendLine($"            {op}");
            }

            if (dropTableOps.Count > 0)
            {
                consolidatedDown.AppendLine("            // Drop tables in reverse order of creation");
                foreach (var op in dropTableOps)
                {
                    consolidatedDown.AppendLine($"            {op}");
                }
            }
        }

        var downBody = consolidatedDown.Length > 0
            ? consolidatedDown.ToString().TrimEnd()
            : "            // No rollback commands found.";

        // 3. Collect extra class members (helper methods, constants, etc.)
        var extraMembersCode = new StringBuilder();
        var seenMembers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var migration in parsedMigrations)
        {
            foreach (var member in migration.ExtraMembers)
            {
                if (seenMembers.Add(member))
                {
                    extraMembersCode.AppendLine();
                    extraMembersCode.AppendLine(Indent(member, 8));
                }
            }
        }

        // 4. Collect using directives
        var usingDirectives = new HashSet<string>(StringComparer.Ordinal)
        {
            "using System;",
            "using Microsoft.EntityFrameworkCore.Migrations;"
        };

        foreach (var migration in parsedMigrations)
        {
            foreach (var u in migration.Usings)
            {
                usingDirectives.Add(u);
            }
        }

        var usingsBlock = string.Join(Environment.NewLine, usingDirectives.OrderBy(u => u));

        // 5. Generate Migration content
        var migrationContent = $@"{usingsBlock}

#nullable disable

namespace {migrationNamespace}
{{
    /// <inheritdoc />
    public partial class {targetClassName} : Migration
    {{
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {{
{upBody}
        }}

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {{
{downBody}
        }}{extraMembersCode}
    }}
}}";

        // 6. Generate Designer content
        var designerUsings = new HashSet<string>(StringComparer.Ordinal)
        {
            "using System;",
            "using Microsoft.EntityFrameworkCore;",
            "using Microsoft.EntityFrameworkCore.Infrastructure;",
            "using Microsoft.EntityFrameworkCore.Metadata;",
            "using Microsoft.EntityFrameworkCore.Migrations;",
            "using Microsoft.EntityFrameworkCore.Storage.ValueConversion;"
        };

        if (parsedSnapshot.Usings != null)
        {
            foreach (var u in parsedSnapshot.Usings)
            {
                designerUsings.Add(u);
            }
        }

        var designerUsingsBlock = string.Join(Environment.NewLine, designerUsings.OrderBy(u => u));

        string targetModelContent;
        if (!string.IsNullOrWhiteSpace(parsedSnapshot.BuildModelBody))
        {
            targetModelContent = Indent(parsedSnapshot.BuildModelBody, 12);
        }
        else
        {
            targetModelContent = $@"            modelBuilder
                .HasAnnotation(""ProductVersion"", ""{efCoreVersion}"")
                .HasAnnotation(""Relational:MaxIdentifierLength"", 128);";
        }

        var designerContent = $@"// <auto-generated />
{designerUsingsBlock}

#nullable disable

namespace {migrationNamespace}
{{
    [DbContext(typeof({_contextName}))]
    [Migration(""{targetMigrationId}"")]
    partial class {targetClassName}
    {{
        /// <inheritdoc />
        protected override void BuildTargetModel(ModelBuilder modelBuilder)
        {{
{targetModelContent}
        }}
    }}
}}";

        return (migrationContent, designerContent);
    }

    private static string Indent(string code, int spaces) =>
        new string(' ', spaces) + code; // Preserve multiline literal contents.

    public static string BuildHistoryScript(string targetId, IReadOnlyList<string> originalIds, bool keepLast, string efCoreVersion)
    {
        if (originalIds.Count == 0 || originalIds.Distinct(StringComparer.Ordinal).Count() != originalIds.Count)
            throw new ArgumentException("Expected a non-empty list of unique original migration IDs.");
        if (keepLast != originalIds.Contains(targetId, StringComparer.Ordinal))
            throw new ArgumentException("Invalid migration target.");
        static string Quote(string value) => "N'" + value.Replace("'", "''") + "'";
        string values = string.Join(",\n", originalIds.Select(id => $"({Quote(id)})"));
        string target = Quote(targetId);
        string version = Quote(efCoreVersion);
        return $"""
-- EF Core consolidation history guard for SQL Server (default dbo history table).
-- For new databases apply the consolidated migration normally; never run this script.
-- Back up and verify schema/data on a disposable copy. History cannot prove schema equivalence.
-- Kept migration (already applied): {(keepLast ? targetId : "(new ID)")}
-- Default: PREVIEW ONLY. Never use on a shared/custom history table without adaptation.
-- Set @Apply = 1 only after all original migrations and schema have been independently verified.
-- Optional @CleanupOldIds only deletes exact folded IDs, never unrelated history.
-- Rolling back the consolidated migration may undo the entire chain.
SET XACT_ABORT ON;
DECLARE @Apply bit = 0;
DECLARE @CleanupOldIds bit = 0;
DECLARE @Target nvarchar(150) = {target};
DECLARE @KeepLast bit = {(keepLast ? 1 : 0)};
DECLARE @Original TABLE (MigrationId nvarchar(150) PRIMARY KEY);
INSERT INTO @Original (MigrationId) VALUES
{values};
IF OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') IS NULL
    THROW 50000, 'Migration history table not found. Do not reconcile a fresh or custom-history database.', 1;
BEGIN TRY
    BEGIN TRANSACTION;
    DECLARE @Expected int = (SELECT COUNT(*) FROM @Original);
    DECLARE @Present int = (SELECT COUNT(*) FROM dbo.__EFMigrationsHistory h WITH (UPDLOCK,HOLDLOCK)
        INNER JOIN @Original o ON h.MigrationId = o.MigrationId);
    DECLARE @HasTarget bit = CASE WHEN EXISTS (
        SELECT 1 FROM dbo.__EFMigrationsHistory WITH (UPDLOCK,HOLDLOCK) WHERE MigrationId = @Target
    ) THEN 1 ELSE 0 END;
    IF @HasTarget = 0 AND (@KeepLast = 1 OR @Present <> @Expected)
        THROW 50001, 'Partial or unsupported migration history. Apply the original chain first; no history was changed.', 1;
    IF @HasTarget = 1 AND @Present <> @Expected AND @Present <> CASE WHEN @KeepLast = 1 THEN 1 ELSE 0 END
        THROW 50002, 'Inconsistent migration history. Manual review required.', 1;
    SELECT @Expected AS ExpectedOriginalIds, @Present AS PresentOriginalIds, @HasTarget AS TargetRecorded, @Apply AS ApplyChanges;
    IF @Apply = 1
    BEGIN
        IF @HasTarget = 0
            INSERT INTO dbo.__EFMigrationsHistory (MigrationId, ProductVersion) VALUES (@Target, {version});
        IF @CleanupOldIds = 1 AND @Present = @Expected
            DELETE h FROM dbo.__EFMigrationsHistory h INNER JOIN @Original o ON h.MigrationId = o.MigrationId
            WHERE h.MigrationId <> @Target;
        COMMIT TRANSACTION;
    END
    ELSE
        ROLLBACK TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
""";
    }

    private static void PrintOptimizationReport(OptimizationResult result)
    {
        Console.WriteLine("\n⚡ Optimization Report:");
        if (result.PrunedMessages.Count == 0 && result.RetainedMessages.Count == 0)
        {
            Console.WriteLine("  • No redundant operations found to prune.");
            return;
        }

        foreach (var msg in result.PrunedMessages)
        {
            Console.WriteLine($"  ✅ {msg}");
        }

        foreach (var msg in result.RetainedMessages)
        {
            Console.WriteLine($"  🛡️  {msg}");
        }
    }
}
