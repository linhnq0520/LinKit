using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace LinKit.Data.Generator;

[Generator]
public class DataGenerator : IIncrementalGenerator
{
    private static readonly SymbolDisplayFormat FullyQualifiedNullableFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
            SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions
                | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier
        );

    private static readonly DiagnosticDescriptor MultiTenantFilterNotEnforced = new(
        id: "LNKDATA001",
        title: "Multi-tenant column is not mapped",
        messageFormat: "Entity '{0}' declares tenant column '{1}' through [MultiTenant], but no mapped property uses that name, so LinKit.Data cannot emit a tenant filter. Rename the property or the attribute argument.",
        category: "LinKit.Data",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Tenant scoping is emitted only when the declared tenant column maps to a property of the entity."
    );

    private static readonly DiagnosticDescriptor PrimaryKeyFallback = new(
        id: "LNKDATA002",
        title: "No primary key was identified",
        messageFormat: "Entity '{0}' has no [PrimaryKey], Id, or entity-name-plus-Id property. Repository generation uses the first mapped property as its key when available; otherwise it falls back to Guid Id.",
        category: "LinKit.Data",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Declare an explicit or conventional primary key to avoid generating repository operations against an arbitrary property."
    );

    private static readonly DiagnosticDescriptor SoftDeleteColumnNotMapped = new(
        id: "LNKDATA003",
        title: "Soft-delete column is not mapped",
        messageFormat: "Entity '{0}' uses [SoftDelete(\"{1}\")], but no mapped property has that column name. Schema synchronization will not create the soft-delete column.",
        category: "LinKit.Data",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Map the soft-delete column as an entity property or add it through a database migration."
    );

    private static readonly DiagnosticDescriptor DataContextEntityNotFound = new(
        id: "LNKDATA004",
        title: "Data context entity was not found",
        messageFormat: "Data context '{0}' references '{1}', but that type is not a mapped [Table] entity in this compilation",
        category: "LinKit.Data",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Declare the referenced entity with [Table] in the consuming compilation."
    );

    private static readonly DiagnosticDescriptor UnsafeSqlIdentifier = new(
        id: "LNKDATA005",
        title: "SQL identifier contains unsafe characters",
        messageFormat: "Identifier '{1}' on entity '{0}' contains quote or bracket characters that cannot be safely embedded in generated SQL. Rename the table/column or remove the quote characters.",
        category: "LinKit.Data",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Generated SQL embeds identifiers as literals; quote characters would break or alter the statement."
    );

    private static readonly DiagnosticDescriptor DataRecordBaseTypeNotInCompilation = new(
        id: "LNKDATA006",
        title: "[DataRecord] inherits mapped members from a referenced assembly",
        messageFormat: "'{0}' projects members inherited from base type '{1}', which is declared outside this compilation. Those members are read from metadata only, so a change to the referenced assembly silently changes the generated projection.",
        category: "LinKit.Data",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Base members of a [DataRecord] are discovered from symbol metadata. Keep the referenced base type on a version that declares every expected property, or re-declare the members in this compilation."
    );

    private static readonly char[] UnsafeIdentifierChars = { '"', '\'', '[', ']', '`' };

    private static bool ContainsUnsafeIdentifierChars(string identifier) =>
        identifier.IndexOfAny(UnsafeIdentifierChars) >= 0;

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // 1. Discover [Table] classes. ForAttributeWithMetadataName is name+namespace exact: Roslyn filters to real
        // matches, so an unrelated attributed class never pays for a semantic model lookup.
        var entityDeclarations = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                "LinKit.Data.TableAttribute",
                predicate: static (node, _) => node is ClassDeclarationSyntax,
                transform: static (ctx, _) => GetEntitySemanticModel(ctx)
            )
            .Where(static m => m is not null)
            .Select(static (m, _) => m!)
            .WithComparer(ModelComparer<EntityModel>.Instance)
            .WithTrackingName("LinKit.Data.Entities");

        // 2. Discover [DataRepository] interfaces
        var repoDeclarations = context
            .SyntaxProvider.CreateSyntaxProvider(
                predicate: static (s, _) =>
                    s is InterfaceDeclarationSyntax i
                    && (
                        i.AttributeLists.Count > 0
                        || i.Identifier.ValueText.EndsWith("Repository", StringComparison.Ordinal)
                    ),
                transform: static (ctx, _) => GetRepositorySemanticModel(ctx)
            )
            .Where(static m => m is not null)
            .Select(static (m, _) => m!)
            .WithComparer(ModelComparer<RepositoryInterfaceModel>.Instance);

        // 3. Discover [DataMigration] classes
        var migrationDeclarations = context
            .SyntaxProvider.CreateSyntaxProvider(
                predicate: static (s, _) =>
                    s is ClassDeclarationSyntax c && c.AttributeLists.Count > 0,
                transform: static (ctx, _) => GetMigrationSemanticModel(ctx)
            )
            .Where(static m => m is not null)
            .Select(static (m, _) => m!)
            .WithComparer(ModelComparer<MigrationModel>.Instance);

        // 4. Discover [DataRecord] classes
        var recordDeclarations = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                "LinKit.Data.DataRecordAttribute",
                predicate: static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                transform: static (ctx, _) => GetDataRecordSemanticModel(ctx)
            )
            .Where(static m => m is not null)
            .Select(static (m, _) => m!)
            .WithComparer(ModelComparer<DataRecordModel>.Instance);

        // 5. Discover [DataContext] classes
        var contextDeclarations = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                "LinKit.Data.DataContextAttribute",
                predicate: static (node, _) => node is ClassDeclarationSyntax,
                transform: static (ctx, _) => GetDataContextSemanticModel(ctx)
            )
            .Where(static m => m is not null)
            .Select(static (m, _) => m!)
            .WithComparer(ModelComparer<DataContextModel>.Instance);

        var rootNamespace = context.AnalyzerConfigOptionsProvider.Select(
            static (provider, _) =>
                provider.GlobalOptions.TryGetValue("build_property.RootNamespace", out var value)
                    ? value
                    : string.Empty
        );

        var combined = entityDeclarations
            .Collect()
            .Combine(repoDeclarations.Collect())
            .Combine(migrationDeclarations.Collect())
            .Combine(recordDeclarations.Collect())
            .Combine(contextDeclarations.Collect())
            .Combine(rootNamespace);

        context.RegisterSourceOutput(
            combined.WithTrackingName("LinKit.Data.Combined"),
            static (spc, source) =>
            {
                spc.CancellationToken.ThrowIfCancellationRequested();

                var entities = source
                    .Left.Left.Left.Left.Left.Where(e => e != null)
                    .Select(e => e!)
                    .ToList();
                var repos = source
                    .Left.Left.Left.Left.Right.Where(r => r != null)
                    .Select(r => r!)
                    .ToList();
                var migrations = source
                    .Left.Left.Left.Right.Where(m => m != null)
                    .Select(m => m!)
                    .ToList();
                var records = source.Left.Left.Right.Where(r => r != null).Select(r => r!).ToList();
                var contexts = source.Left.Right.Where(c => c != null).Select(c => c!).ToList();
                var rootNamespaceValue = string.IsNullOrWhiteSpace(source.Right)
                    ? entities.FirstOrDefault()?.AssemblyName
                        ?? migrations.FirstOrDefault()?.AssemblyName
                        ?? string.Empty
                    : source.Right;
                var generatedNamespace = string.IsNullOrWhiteSpace(rootNamespaceValue)
                    ? "Generated"
                    : $"{rootNamespaceValue}.Generated";

                // Never mutate a pipeline model: the cached instance is compared on the next run and a mutation makes
                // it look changed (and bakes the current root namespace into the cache). Work on a shallow copy instead.
                entities = entities
                    .Select(entity =>
                        entity.RepositoryInterfaceName is not null
                        && string.IsNullOrWhiteSpace(entity.RepositoryInterfaceNamespace)
                            ? entity.WithRepositoryNamespace(rootNamespaceValue)
                            : entity
                    )
                    .ToList();

                foreach (var dataContext in contexts)
                {
                    foreach (var entityType in dataContext.EntityTypeNames)
                    {
                        if (
                            !entities.Any(entity =>
                                string.Equals(entity.FullName, entityType, StringComparison.Ordinal)
                            )
                        )
                        {
                            spc.ReportDiagnostic(
                                Diagnostic.Create(
                                    DataContextEntityNotFound,
                                    dataContext.Location,
                                    dataContext.ClassName,
                                    entityType
                                )
                            );
                        }
                    }
                }

                foreach (var entity in entities)
                {
                    if (
                        entity.TenantColumn is not null
                        && entity.Location is not null
                        && !entity.Properties.Any(property =>
                            string.Equals(
                                property.ColumnName,
                                entity.TenantColumn,
                                StringComparison.OrdinalIgnoreCase
                            )
                            || string.Equals(
                                property.PropertyName,
                                entity.TenantColumn,
                                StringComparison.OrdinalIgnoreCase
                            )
                        )
                    )
                    {
                        spc.ReportDiagnostic(
                            Diagnostic.Create(
                                MultiTenantFilterNotEnforced,
                                entity.Location,
                                entity.FullName,
                                entity.TenantColumn
                            )
                        );
                    }

                    if (entity.HasFallbackPrimaryKey && entity.Location is not null)
                    {
                        spc.ReportDiagnostic(
                            Diagnostic.Create(PrimaryKeyFallback, entity.Location, entity.FullName)
                        );
                    }

                    if (
                        entity.SoftDeleteColumn is not null
                        && entity.Location is not null
                        && !entity.Properties.Any(property =>
                            string.Equals(
                                property.ColumnName,
                                entity.SoftDeleteColumn,
                                StringComparison.OrdinalIgnoreCase
                            )
                        )
                    )
                    {
                        spc.ReportDiagnostic(
                            Diagnostic.Create(
                                SoftDeleteColumnNotMapped,
                                entity.Location,
                                entity.FullName,
                                entity.SoftDeleteColumn
                            )
                        );
                    }

                    if (entity.Location is not null)
                    {
                        if (ContainsUnsafeIdentifierChars(entity.TableName))
                        {
                            spc.ReportDiagnostic(
                                Diagnostic.Create(
                                    UnsafeSqlIdentifier,
                                    entity.Location,
                                    entity.FullName,
                                    entity.TableName
                                )
                            );
                        }

                        foreach (var property in entity.Properties)
                        {
                            if (ContainsUnsafeIdentifierChars(property.ColumnName))
                            {
                                spc.ReportDiagnostic(
                                    Diagnostic.Create(
                                        UnsafeSqlIdentifier,
                                        entity.Location,
                                        entity.FullName,
                                        property.ColumnName
                                    )
                                );
                            }
                        }
                    }
                }

                foreach (var record in records)
                {
                    if (record.Location is null)
                        continue;
                    foreach (var baseTypeName in record.MetadataBaseTypeNames)
                    {
                        spc.ReportDiagnostic(
                            Diagnostic.Create(
                                DataRecordBaseTypeNotInCompilation,
                                record.Location,
                                record.ClassName,
                                baseTypeName
                            )
                        );
                    }
                }

                if (
                    entities.Count == 0
                    && migrations.Count == 0
                    && records.Count == 0
                    && contexts.Count == 0
                )
                {
                    return;
                }

                if (entities.Count > 0)
                {
                    // Generate Mappers
                    var mappersSrc = GenerateMappers(entities, generatedNamespace);
                    spc.AddSource(
                        "LinKit.Data.Mappers.g.cs",
                        SourceText.From(mappersSrc, Encoding.UTF8)
                    );

                    // Generate Schema Provider
                    var schemaSrc = GenerateSchemaProvider(entities, generatedNamespace);
                    spc.AddSource(
                        "LinKit.Data.SchemaProvider.g.cs",
                        SourceText.From(schemaSrc, Encoding.UTF8)
                    );

                    var repositoryInterfacesSrc = GenerateRepositoryInterfaces(entities);
                    if (entities.Any(entity => entity.RepositoryInterfaceFullName is not null))
                        spc.AddSource(
                            "LinKit.Data.RepositoryContracts.g.cs",
                            SourceText.From(repositoryInterfacesSrc, Encoding.UTF8)
                        );

                    // Generate Repositories
                    var reposSrc = GenerateRepositories(entities, repos, rootNamespaceValue);
                    spc.AddSource(
                        "LinKit.Data.Repositories.g.cs",
                        SourceText.From(reposSrc, Encoding.UTF8)
                    );

                    // Generate Typed AOT ORM (Table, Map, Patch, TypedRepository, Extensions)
                    var typedOrmSrc = GenerateTypedORM(entities, generatedNamespace);
                    spc.AddSource(
                        "LinKit.Data.TypedORM.g.cs",
                        SourceText.From(typedOrmSrc, Encoding.UTF8)
                    );
                }

                if (records.Count > 0)
                {
                    var projectionsSrc = GenerateProjections(records, entities);
                    spc.AddSource(
                        "LinKit.Data.Projections.g.cs",
                        SourceText.From(projectionsSrc, Encoding.UTF8)
                    );
                }

                if (contexts.Count > 0)
                {
                    var contextsSrc = GenerateContexts(contexts, entities);
                    spc.AddSource(
                        "LinKit.Data.Contexts.g.cs",
                        SourceText.From(contextsSrc, Encoding.UTF8)
                    );
                }

                if (migrations.Count > 0)
                {
                    // Generate Migration Registry
                    var migrationsSrc = GenerateMigrationsRegistry(migrations, generatedNamespace);
                    spc.AddSource(
                        "LinKit.Data.Migrations.g.cs",
                        SourceText.From(migrationsSrc, Encoding.UTF8)
                    );
                }

                // Generate Dependency Injection
                var diSrc = GenerateDependencyInjection(
                    entities,
                    repos,
                    migrations,
                    contexts,
                    rootNamespaceValue,
                    generatedNamespace
                );
                spc.AddSource(
                    "LinKit.Data.DependencyInjection.g.cs",
                    SourceText.From(diSrc, Encoding.UTF8)
                );
            }
        );
    }

    private static MigrationModel? GetMigrationSemanticModel(GeneratorSyntaxContext ctx)
    {
        var classDecl = (ClassDeclarationSyntax)ctx.Node;
        var symbol = ctx.SemanticModel.GetDeclaredSymbol(classDecl);
        if (symbol == null)
            return null;

        var migrationAttr = symbol
            .GetAttributes()
            .FirstOrDefault(a =>
                IsLinKitAttribute(a, "MigrationAttribute")
                || IsLinKitAttribute(a, "Migration")
                || IsLinKitAttribute(a, "DataMigrationAttribute")
                || IsLinKitAttribute(a, "DataMigration")
            );

        if (migrationAttr == null)
            return null;

        string version = "";
        string description = "";

        if (
            migrationAttr.ConstructorArguments.Length > 0
            && migrationAttr.ConstructorArguments[0].Value is string v
        )
        {
            version = v;
        }

        foreach (var named in migrationAttr.NamedArguments)
        {
            if (named.Key == "Version" && named.Value.Value is string ver)
                version = ver;
            if (named.Key == "Description" && named.Value.Value is string desc)
                description = desc;
        }

        if (string.IsNullOrWhiteSpace(version))
            return null;

        return new MigrationModel
        {
            ClassFullName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            ClassName = symbol.Name,
            AssemblyName = symbol.ContainingAssembly.Name,
            Version = version,
            Description = description,
        };
    }

    private static EntityModel? GetEntitySemanticModel(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol classSymbol)
            return null;

        var tableAttr = classSymbol
            .GetAttributes()
            .FirstOrDefault(a =>
                IsLinKitAttribute(a, "TableAttribute")
                || a.AttributeClass?.ToDisplayString() == "LinKit.Data.TableAttribute"
            );

        if (tableAttr == null)
            return null;

        string tableName = classSymbol.Name;
        if (
            tableAttr.ConstructorArguments.Length > 0
            && tableAttr.ConstructorArguments[0].Value is string customName
            && !string.IsNullOrWhiteSpace(customName)
        )
        {
            tableName = customName;
        }

        string? schema = null;
        var schemaNamed = tableAttr.NamedArguments.FirstOrDefault(kv => kv.Key == "Schema");
        if (schemaNamed.Value.Value is string sVal && !string.IsNullOrWhiteSpace(sVal))
        {
            schema = sVal;
        }

        string? tableComment = null;
        var commentNamed = tableAttr.NamedArguments.FirstOrDefault(kv => kv.Key == "Comment");
        if (commentNamed.Value.Value is string cVal && !string.IsNullOrWhiteSpace(cVal))
        {
            tableComment = cVal;
        }
        else
        {
            var commentAttr = classSymbol
                .GetAttributes()
                .FirstOrDefault(a =>
                    IsLinKitAttribute(a, "CommentAttribute")
                    || a.AttributeClass?.ToDisplayString() == "LinKit.Data.CommentAttribute"
                );
            if (
                commentAttr != null
                && commentAttr.ConstructorArguments.Length > 0
                && commentAttr.ConstructorArguments[0].Value is string tcVal
            )
            {
                tableComment = tcVal;
            }
        }

        var checkConstraints = new List<CheckConstraintModel>();
        foreach (
            var chkAttr in classSymbol
                .GetAttributes()
                .Where(a =>
                    IsLinKitAttribute(a, "CheckConstraintAttribute")
                    || a.AttributeClass?.ToDisplayString() == "LinKit.Data.CheckConstraintAttribute"
                )
        )
        {
            if (
                chkAttr.ConstructorArguments.Length > 0
                && chkAttr.ConstructorArguments[0].Value is string sqlExpr
            )
            {
                string? chkName = null;
                var nArg = chkAttr.NamedArguments.FirstOrDefault(k => k.Key == "Name");
                if (nArg.Value.Value is string nameVal)
                    chkName = nameVal;
                checkConstraints.Add(
                    new CheckConstraintModel { SqlExpression = sqlExpr, Name = chkName }
                );
            }
        }

        var compositeIndexes = new List<CompositeIndexModel>();
        foreach (
            var cIdxAttr in classSymbol
                .GetAttributes()
                .Where(a =>
                    IsLinKitAttribute(a, "CompositeIndexAttribute")
                    || a.AttributeClass?.ToDisplayString() == "LinKit.Data.CompositeIndexAttribute"
                )
        )
        {
            if (
                cIdxAttr.ConstructorArguments.Length >= 2
                && cIdxAttr.ConstructorArguments[0].Value is string idxName
                && cIdxAttr.ConstructorArguments[1].Values is var colConstants
            )
            {
                var colList = colConstants
                    .Select(c => c.Value?.ToString())
                    .Where(s => !string.IsNullOrEmpty(s))
                    .Select(s => s!)
                    .ToList();
                bool isUnique = false;
                var uNamed = cIdxAttr.NamedArguments.FirstOrDefault(k => k.Key == "IsUnique");
                if (uNamed.Value.Value is bool uVal)
                    isUnique = uVal;
                compositeIndexes.Add(
                    new CompositeIndexModel
                    {
                        IndexName = idxName,
                        ColumnNames = colList,
                        IsUnique = isUnique,
                    }
                );
            }
        }

        var repositoryAttribute = classSymbol
            .GetAttributes()
            .FirstOrDefault(a =>
                IsLinKitAttribute(a, "DataRepositoryAttribute")
                || a.AttributeClass?.ToDisplayString() == "LinKit.Data.DataRepositoryAttribute"
            );
        string? repositoryInterfaceName = $"I{classSymbol.Name}Repository";
        string? repositoryInterfaceNamespace = null;
        if (repositoryAttribute != null)
        {
            var configuredInterfaceName =
                repositoryAttribute.ConstructorArguments.FirstOrDefault().Value as string;
            if (!string.IsNullOrWhiteSpace(configuredInterfaceName))
                repositoryInterfaceName = configuredInterfaceName;

            repositoryInterfaceNamespace =
                repositoryAttribute
                    .NamedArguments.FirstOrDefault(argument => argument.Key == "Namespace")
                    .Value.Value as string;
        }

        string? softDeleteColumn = null;
        var softDeleteAttr = classSymbol
            .GetAttributes()
            .FirstOrDefault(a =>
                IsLinKitAttribute(a, "SoftDeleteAttribute")
                || a.AttributeClass?.ToDisplayString() == "LinKit.Data.SoftDeleteAttribute"
            );
        if (softDeleteAttr != null)
        {
            softDeleteColumn =
                softDeleteAttr.ConstructorArguments.Length > 0
                && softDeleteAttr.ConstructorArguments[0].Value is string sCol
                    ? sCol
                    : "DeletedAt";
        }

        string? tenantColumn = null;
        var tenantAttr = classSymbol
            .GetAttributes()
            .FirstOrDefault(a =>
                IsLinKitAttribute(a, "MultiTenantAttribute")
                || a.AttributeClass?.ToDisplayString() == "LinKit.Data.MultiTenantAttribute"
            );
        if (tenantAttr != null)
        {
            tenantColumn =
                tenantAttr.ConstructorArguments.Length > 0
                && tenantAttr.ConstructorArguments[0].Value is string tCol
                    ? tCol
                    : "TenantId";
        }

        // [TenantKey] on a property is the property-level alternative to [MultiTenant]; the class-level column name wins
        // when both are present so an explicit [MultiTenant] argument is never silently overridden.
        string? tenantKeyProperty = null;

        var properties = new List<PropertyModel>();
        // Traverse class hierarchy to include inherited properties (walk up base types)
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var currentSymbol = classSymbol as INamedTypeSymbol;
        var columnOrders = new Dictionary<string, int>(StringComparer.Ordinal);
        while (currentSymbol != null && currentSymbol.SpecialType == SpecialType.None)
        {
            var levelStart = properties.Count;
            foreach (var member in currentSymbol.GetMembers().OfType<IPropertySymbol>())
            {
                if (member.IsStatic || member.DeclaredAccessibility != Accessibility.Public)
                    continue;
                if (member.GetMethod == null || member.SetMethod == null)
                    continue;
                if (!seen.Add(member.Name))
                    continue; // derived class takes precedence

                // Check [IgnoreColumn]
                if (
                    member
                        .GetAttributes()
                        .Any(a =>
                            IsLinKitAttribute(a, "IgnoreColumnAttribute")
                            || a.AttributeClass?.ToDisplayString()
                                == "LinKit.Data.IgnoreColumnAttribute"
                        )
                )
                    continue;

                string colName = member.Name;
                string? customSqlType = null;
                int? maxLength = null;
                bool isFixedLength = false;
                int? precision = null;
                int? scale = null;
                bool? nullableOverride = null;
                string? defaultValueSql = null;
                bool isUnicode = true;
                bool isJson = false;
                bool isConcurrencyCheck = false;
                string? colComment = null;
                string? fkTargetTable = null;
                string? fkTargetColumn = null;
                int? fkOnDelete = null;

                var colAttr = member
                    .GetAttributes()
                    .FirstOrDefault(a =>
                        IsLinKitAttribute(a, "ColumnAttribute")
                        || a.AttributeClass?.ToDisplayString() == "LinKit.Data.ColumnAttribute"
                    );
                if (colAttr != null)
                {
                    if (
                        colAttr.ConstructorArguments.Length > 0
                        && colAttr.ConstructorArguments[0].Value is string cName
                    )
                        colName = cName;

                    var orderNamed = colAttr.NamedArguments.FirstOrDefault(kv => kv.Key == "Order");
                    if (orderNamed.Value.Value is int orderVal)
                        columnOrders[member.Name] = orderVal;

                    var customSqlNamed = colAttr.NamedArguments.FirstOrDefault(kv =>
                        kv.Key == "CustomSqlType"
                    );
                    if (customSqlNamed.Value.Value is string cSql)
                        customSqlType = cSql;

                    var lenNamed = colAttr.NamedArguments.FirstOrDefault(kv => kv.Key == "Length");
                    if (lenNamed.Value.Value is int lenVal && lenVal > 0)
                        maxLength = lenVal;

                    var precNamed = colAttr.NamedArguments.FirstOrDefault(kv =>
                        kv.Key == "Precision"
                    );
                    if (precNamed.Value.Value is int pVal && pVal > 0)
                        precision = pVal;

                    var scaleNamed = colAttr.NamedArguments.FirstOrDefault(kv => kv.Key == "Scale");
                    if (scaleNamed.Value.Value is int sScaleVal && sScaleVal > 0)
                        scale = sScaleVal;

                    var nullableNamed = colAttr.NamedArguments.FirstOrDefault(kv =>
                        kv.Key == "IsNullable"
                    );
                    if (nullableNamed.Value.Value is bool nullableValue)
                        nullableOverride = nullableValue;

                    var commNamed = colAttr.NamedArguments.FirstOrDefault(kv =>
                        kv.Key == "Comment"
                    );
                    if (commNamed.Value.Value is string cmVal)
                        colComment = cmVal;
                }

                // [MaxLength]
                var maxLenAttr = member
                    .GetAttributes()
                    .FirstOrDefault(a =>
                        IsLinKitAttribute(a, "MaxLengthAttribute")
                        || a.AttributeClass?.ToDisplayString() == "LinKit.Data.MaxLengthAttribute"
                    );
                if (
                    maxLenAttr != null
                    && maxLenAttr.ConstructorArguments.Length > 0
                    && maxLenAttr.ConstructorArguments[0].Value is int mlVal
                )
                {
                    maxLength = mlVal;
                }

                // [FixedLength]
                var fixedLenAttr = member
                    .GetAttributes()
                    .FirstOrDefault(a =>
                        IsLinKitAttribute(a, "FixedLengthAttribute")
                        || a.AttributeClass?.ToDisplayString() == "LinKit.Data.FixedLengthAttribute"
                    );
                if (
                    fixedLenAttr != null
                    && fixedLenAttr.ConstructorArguments.Length > 0
                    && fixedLenAttr.ConstructorArguments[0].Value is int flVal
                )
                {
                    maxLength = flVal;
                    isFixedLength = true;
                }

                // [DecimalPrecision]
                var decPrecAttr = member
                    .GetAttributes()
                    .FirstOrDefault(a =>
                        IsLinKitAttribute(a, "DecimalPrecisionAttribute")
                        || a.AttributeClass?.ToDisplayString()
                            == "LinKit.Data.DecimalPrecisionAttribute"
                    );
                if (decPrecAttr != null && decPrecAttr.ConstructorArguments.Length > 0)
                {
                    if (decPrecAttr.ConstructorArguments[0].Value is int pVal)
                        precision = pVal;
                    if (
                        decPrecAttr.ConstructorArguments.Length > 1
                        && decPrecAttr.ConstructorArguments[1].Value is int scVal
                    )
                        scale = scVal;
                }

                // [DefaultValueSql]
                var defValAttr = member
                    .GetAttributes()
                    .FirstOrDefault(a =>
                        IsLinKitAttribute(a, "DefaultValueSqlAttribute")
                        || a.AttributeClass?.ToDisplayString()
                            == "LinKit.Data.DefaultValueSqlAttribute"
                    );
                if (
                    defValAttr != null
                    && defValAttr.ConstructorArguments.Length > 0
                    && defValAttr.ConstructorArguments[0].Value is string defVal
                )
                {
                    defaultValueSql = defVal;
                }

                // [Unicode]
                var uniAttr = member
                    .GetAttributes()
                    .FirstOrDefault(a =>
                        IsLinKitAttribute(a, "UnicodeAttribute")
                        || a.AttributeClass?.ToDisplayString() == "LinKit.Data.UnicodeAttribute"
                    );
                if (
                    uniAttr != null
                    && uniAttr.ConstructorArguments.Length > 0
                    && uniAttr.ConstructorArguments[0].Value is bool uniVal
                )
                {
                    isUnicode = uniVal;
                }

                // [JsonColumn]
                string? jsonContextTypeFullName = null;
                var jsonAttr = member
                    .GetAttributes()
                    .FirstOrDefault(a =>
                        IsLinKitAttribute(a, "JsonColumnAttribute")
                        || a.AttributeClass?.ToDisplayString() == "LinKit.Data.JsonColumnAttribute"
                    );
                if (jsonAttr != null)
                {
                    isJson = true;
                    if (
                        jsonAttr.ConstructorArguments.Length > 0
                        && jsonAttr.ConstructorArguments[0].Value is ITypeSymbol customCtx
                    )
                    {
                        jsonContextTypeFullName = customCtx.ToDisplayString(
                            SymbolDisplayFormat.FullyQualifiedFormat
                        );
                    }
                    else
                    {
                        var namedCtx = jsonAttr.NamedArguments.FirstOrDefault(k =>
                            k.Key == "JsonSerializerContextType"
                        );
                        if (namedCtx.Value.Value is ITypeSymbol namedCustomCtx)
                        {
                            jsonContextTypeFullName = namedCustomCtx.ToDisplayString(
                                SymbolDisplayFormat.FullyQualifiedFormat
                            );
                        }
                    }
                }

                // [ConcurrencyCheck] and [ConcurrencyToken] are interchangeable spellings of the same concept.
                if (
                    member
                        .GetAttributes()
                        .Any(a =>
                            IsLinKitAttribute(a, "ConcurrencyCheckAttribute")
                            || a.AttributeClass?.ToDisplayString()
                                == "LinKit.Data.ConcurrencyCheckAttribute"
                            || IsLinKitAttribute(a, "ConcurrencyTokenAttribute")
                            || a.AttributeClass?.ToDisplayString()
                                == "LinKit.Data.ConcurrencyTokenAttribute"
                        )
                )
                {
                    isConcurrencyCheck = true;
                }

                // [TenantKey] marks the tenant property when the class does not declare [MultiTenant].
                if (
                    tenantKeyProperty is null
                    && member
                        .GetAttributes()
                        .Any(a =>
                            IsLinKitAttribute(a, "TenantKeyAttribute")
                            || a.AttributeClass?.ToDisplayString()
                                == "LinKit.Data.TenantKeyAttribute"
                        )
                )
                {
                    tenantKeyProperty = member.Name;
                }

                // [Comment]
                var commAttr = member
                    .GetAttributes()
                    .FirstOrDefault(a =>
                        IsLinKitAttribute(a, "CommentAttribute")
                        || a.AttributeClass?.ToDisplayString() == "LinKit.Data.CommentAttribute"
                    );
                if (
                    commAttr != null
                    && commAttr.ConstructorArguments.Length > 0
                    && commAttr.ConstructorArguments[0].Value is string commStr
                )
                {
                    colComment = commStr;
                }

                // [ForeignKey]
                var fkAttr = member
                    .GetAttributes()
                    .FirstOrDefault(a =>
                        IsLinKitAttribute(a, "ForeignKeyAttribute")
                        || a.AttributeClass?.ToDisplayString() == "LinKit.Data.ForeignKeyAttribute"
                    );
                if (
                    fkAttr != null
                    && fkAttr.ConstructorArguments.Length > 0
                    && fkAttr.ConstructorArguments[0].Value is string targetTable
                )
                {
                    fkTargetTable = targetTable;
                    var targetColArg = fkAttr.NamedArguments.FirstOrDefault(k =>
                        k.Key == "TargetColumn"
                    );
                    if (targetColArg.Value.Value is string tCol)
                        fkTargetColumn = tCol;

                    var onDeleteArg = fkAttr.NamedArguments.FirstOrDefault(k =>
                        k.Key == "OnDelete"
                    );
                    if (onDeleteArg.Value.Value is int odVal)
                        fkOnDelete = odVal;
                }

                // Check if member is Enum
                bool isEnum =
                    member.Type.TypeKind == TypeKind.Enum
                    || (
                        member.Type is INamedTypeSymbol ntsEnum
                        && ntsEnum.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
                        && ntsEnum.TypeArguments[0].TypeKind == TypeKind.Enum
                    );

                bool isPk = false;
                bool isAutoIncrement = false;
                var pkAttr = member
                    .GetAttributes()
                    .FirstOrDefault(a =>
                        IsLinKitAttribute(a, "PrimaryKeyAttribute")
                        || a.AttributeClass?.ToDisplayString() == "LinKit.Data.PrimaryKeyAttribute"
                    );
                if (pkAttr != null)
                {
                    isPk = true;
                    if (
                        pkAttr.ConstructorArguments.Length > 0
                        && pkAttr.ConstructorArguments[0].Value is bool auto
                    )
                    {
                        isAutoIncrement = auto;
                    }
                    var autoNamed = pkAttr.NamedArguments.FirstOrDefault(kv =>
                        kv.Key == "AutoIncrement"
                    );
                    if (autoNamed.Value.Value is bool autoNamedVal)
                        isAutoIncrement = autoNamedVal;
                }
                else if (
                    member.Name.Equals("Id", StringComparison.OrdinalIgnoreCase)
                    || member.Name.Equals(
                        classSymbol.Name + "Id",
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                {
                    isPk = true;
                    if (
                        member.Type.SpecialType == SpecialType.System_Int32
                        || member.Type.SpecialType == SpecialType.System_Int64
                    )
                    {
                        isAutoIncrement = true;
                    }
                }

                // Identity only makes sense for integral keys; Guid/string/etc. keys are assigned by the application.
                if (
                    isAutoIncrement
                    && member.Type.SpecialType != SpecialType.System_Int32
                    && member.Type.SpecialType != SpecialType.System_Int64
                    && member.Type.SpecialType != SpecialType.System_Int16
                )
                    isAutoIncrement = false;

                bool isIndexed = false;
                bool isUniqueIndex = false;
                string? idxName = null;
                var idxAttr = member
                    .GetAttributes()
                    .FirstOrDefault(a =>
                        IsLinKitAttribute(a, "IndexedAttribute")
                        || a.AttributeClass?.ToDisplayString() == "LinKit.Data.IndexedAttribute"
                    );
                if (idxAttr != null)
                {
                    isIndexed = true;
                    if (
                        idxAttr.ConstructorArguments.Length > 0
                        && idxAttr.ConstructorArguments[0].Value is bool uVal
                    )
                    {
                        isUniqueIndex = uVal;
                    }
                    var uNamed = idxAttr.NamedArguments.FirstOrDefault(kv => kv.Key == "IsUnique");
                    if (uNamed.Value.Value is bool uNamedVal)
                        isUniqueIndex = uNamedVal;

                    var inNamed = idxAttr.NamedArguments.FirstOrDefault(kv =>
                        kv.Key == "IndexName"
                    );
                    if (inNamed.Value.Value is string inVal)
                        idxName = inVal;
                }

                bool isNullable =
                    nullableOverride
                    ?? (
                        member.NullableAnnotation == NullableAnnotation.Annotated
                        || (
                            member.Type.IsReferenceType
                            && member.NullableAnnotation == NullableAnnotation.None
                        )
                        || (
                            member.Type is INamedTypeSymbol nts
                            && nts.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
                        )
                    );
                if (isPk)
                    isNullable = false;

                var underlyingType =
                    (
                        member.Type is INamedTypeSymbol ntsNullable
                        && ntsNullable.OriginalDefinition.SpecialType
                            == SpecialType.System_Nullable_T
                    )
                        ? ntsNullable.TypeArguments[0]
                        : member.Type;

                properties.Add(
                    new PropertyModel
                    {
                        PropertyName = member.Name,
                        ColumnName = colName,
                        TypeFullName = member.Type.ToDisplayString(
                            SymbolDisplayFormat.FullyQualifiedFormat
                        ),
                        CleanTypeName = member.Type.ToDisplayString(
                            SymbolDisplayFormat.MinimallyQualifiedFormat
                        ),
                        UnderlyingClrTypeName = underlyingType
                            .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                            .Replace("global::", ""),
                        IsPrimaryKey = isPk,
                        IsAutoIncrement = isAutoIncrement,
                        IsNullable = isNullable,
                        IsIndexed = isIndexed,
                        IsUniqueIndex = isUniqueIndex,
                        IndexName = idxName,
                        CustomSqlType = customSqlType,
                        MaxLength = maxLength,
                        IsFixedLength = isFixedLength,
                        Precision = precision,
                        Scale = scale,
                        DefaultValueSql = defaultValueSql,
                        IsUnicode = isUnicode,
                        IsJson = isJson,
                        IsConcurrencyCheck = isConcurrencyCheck,
                        Comment = colComment,
                        ForeignKeyTargetTable = fkTargetTable,
                        ForeignKeyTargetColumn = fkTargetColumn,
                        ForeignKeyOnDelete = fkOnDelete,
                        IsEnum = isEnum,
                        JsonContextTypeFullName = jsonContextTypeFullName,
                    }
                );
            }
            // Base-class members go before derived ones.
            if (levelStart > 0 && properties.Count > levelStart)
            {
                var block = properties.GetRange(levelStart, properties.Count - levelStart);
                properties.RemoveRange(levelStart, block.Count);
                properties.InsertRange(0, block);
            }
            currentSymbol = currentSymbol.BaseType;
        }

        tenantColumn ??= tenantKeyProperty;

        if (columnOrders.Count > 0)
        {
            // Stable sort: LINQ OrderBy preserves relative order of equal keys.
            var sorted = properties
                .OrderBy(p => columnOrders.TryGetValue(p.PropertyName, out var o) ? o : 0)
                .ToList();
            properties.Clear();
            properties.AddRange(sorted);
        }

        bool hasRecognizedPrimaryKey = properties.Any(p => p.IsPrimaryKey);
        var pk = properties.FirstOrDefault(p => p.IsPrimaryKey) ?? properties.FirstOrDefault();

        return new EntityModel
        {
            Name = classSymbol.Name,
            Namespace = classSymbol.ContainingNamespace.IsGlobalNamespace
                ? ""
                : classSymbol.ContainingNamespace.ToDisplayString(),
            FullName = classSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            AssemblyName = classSymbol.ContainingAssembly.Name,
            RepositoryInterfaceName = repositoryInterfaceName,
            RepositoryInterfaceNamespace = repositoryInterfaceNamespace,
            TableName = tableName,
            Schema = schema,
            TableComment = tableComment,
            CheckConstraints = checkConstraints,
            CompositeIndexes = compositeIndexes,
            SoftDeleteColumn = softDeleteColumn,
            TenantColumn = tenantColumn,
            Location = classSymbol.Locations.FirstOrDefault(),
            HasFallbackPrimaryKey = !hasRecognizedPrimaryKey,
            Properties = properties,
            PrimaryKey = pk,
        };
    }

    private static RepositoryInterfaceModel? GetRepositorySemanticModel(GeneratorSyntaxContext ctx)
    {
        var interfaceDecl = (InterfaceDeclarationSyntax)ctx.Node;
        var symbol = ctx.SemanticModel.GetDeclaredSymbol(interfaceDecl);
        if (symbol is not INamedTypeSymbol interfaceSymbol)
            return null;

        var repoAttr = interfaceSymbol
            .GetAttributes()
            .FirstOrDefault(a =>
                IsLinKitAttribute(a, "DataRepositoryAttribute")
                || a.AttributeClass?.ToDisplayString() == "LinKit.Data.DataRepositoryAttribute"
            );

        if (
            repoAttr == null
            && !interfaceSymbol.Name.EndsWith("Repository", StringComparison.Ordinal)
        )
            return null;

        string? entityFullName = null;
        string? idTypeFullName = null;

        // Check IRepository<TEntity, TId> interface inheritance
        foreach (var iface in interfaceSymbol.AllInterfaces)
        {
            if (iface.Name == "IRepository" && iface.TypeArguments.Length == 2)
            {
                entityFullName = iface
                    .TypeArguments[0]
                    .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                idTypeFullName = iface
                    .TypeArguments[1]
                    .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                break;
            }
        }

        var methods = new List<MethodQueryModel>();
        foreach (var member in interfaceSymbol.GetMembers().OfType<IMethodSymbol>())
        {
            var sqlAttr = member
                .GetAttributes()
                .FirstOrDefault(a =>
                    IsLinKitAttribute(a, "SqlQueryAttribute")
                    || a.AttributeClass?.ToDisplayString() == "LinKit.Data.SqlQueryAttribute"
                );

            string? sql = null;
            if (
                sqlAttr != null
                && sqlAttr.ConstructorArguments.Length > 0
                && sqlAttr.ConstructorArguments[0].Value is string sVal
            )
            {
                sql = sVal;
            }

            bool returnsList =
                member.ReturnType.ToDisplayString().Contains("List<")
                || member.ReturnType.ToDisplayString().Contains("IEnumerable<");

            var parameters = member
                .Parameters.Select(p => new ParameterModel
                {
                    Name = p.Name,
                    TypeFullName = p.Type.ToDisplayString(FullyQualifiedNullableFormat),
                })
                .ToList();

            methods.Add(
                new MethodQueryModel
                {
                    MethodName = member.Name,
                    ReturnTypeFullName = member.ReturnType.ToDisplayString(
                        FullyQualifiedNullableFormat
                    ),
                    ReturnsList = returnsList,
                    CustomSql = sql,
                    Parameters = parameters,
                }
            );
        }

        return new RepositoryInterfaceModel
        {
            InterfaceName = interfaceSymbol.Name,
            InterfaceFullName = interfaceSymbol.ToDisplayString(
                SymbolDisplayFormat.FullyQualifiedFormat
            ),
            EntityFullName = entityFullName ?? "",
            IdTypeFullName = idTypeFullName ?? "global::System.Guid",
            QueryMethods = methods,
        };
    }

    private static string GenerateMappers(List<EntityModel> entities, string generatedNamespace)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Data;");
        sb.AppendLine("using System.Data.Common;");
        sb.AppendLine("using System.Text.Json;");
        sb.AppendLine("using LinKit.Data;");
        sb.AppendLine();
        sb.AppendLine($"namespace {generatedNamespace};");
        sb.AppendLine();
        sb.AppendLine("public static class DataReaderGeneratedExtensions");
        sb.AppendLine("{");
        sb.AppendLine("    private static int ResolveOrdinal(DbDataReader reader, string column)");
        sb.AppendLine("    {");
        sb.AppendLine("        try { return reader.GetOrdinal(column); }");
        sb.AppendLine("        catch (IndexOutOfRangeException) { return -1; }");
        sb.AppendLine("    }");
        sb.AppendLine();
        foreach (var entity in entities)
        {
            // We build a ColumnOrdinalMap once per reader call using GetOrdinal(), which is O(1) per column
            // after the initial mapping. This is safe for any SQL that returns these columns.
            sb.AppendLine(
                $"    public static int[] {entity.Name}Ordinals(this DbDataReader reader)"
            );
            sb.AppendLine("    {");
            sb.AppendLine($"        var ords = new int[{entity.Properties.Count}];");
            for (int i = 0; i < entity.Properties.Count; i++)
            {
                sb.AppendLine(
                    $"        ords[{i}] = ResolveOrdinal(reader, \"{entity.Properties[i].ColumnName}\");"
                );
            }
            sb.AppendLine("        return ords;");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine(
                $"    public static {entity.FullName} Read{entity.Name}(this DbDataReader reader) => reader.Read{entity.Name}(reader.{entity.Name}Ordinals());"
            );
            sb.AppendLine();
            sb.AppendLine(
                $"    public static {entity.FullName} Read{entity.Name}(this DbDataReader reader, int[] ords)"
            );
            sb.AppendLine("    {");
            sb.AppendLine($"        var entity = new {entity.FullName}();");

            for (int propIndex = 0; propIndex < entity.Properties.Count; propIndex++)
            {
                var p = entity.Properties[propIndex];
                var cleanType = p.CleanTypeName.TrimEnd('?');

                // Ordinals are resolved by column NAME once per result set; columns absent from the SELECT are skipped.
                sb.AppendLine($"        {{");
                sb.AppendLine($"            int ord_{p.PropertyName} = ords[{propIndex}];");
                sb.AppendLine(
                    $"            if (ord_{p.PropertyName} >= 0 && !reader.IsDBNull(ord_{p.PropertyName}))"
                );
                sb.Append($"            ");

                if (p.IsJson)
                {
                    if (!string.IsNullOrEmpty(p.JsonContextTypeFullName))
                    {
                        sb.AppendLine(
                            $"{{ var s = reader.GetString(ord_{p.PropertyName}); entity.{p.PropertyName} = !string.IsNullOrEmpty(s) ? ({p.TypeFullName})JsonSerializer.Deserialize(s, typeof({p.TypeFullName}), {p.JsonContextTypeFullName}.Default)! : default!; }}"
                        );
                    }
                    else
                    {
                        sb.AppendLine(
                            $"{{ var s = reader.GetString(ord_{p.PropertyName}); var ctx = LinKitDataJsonSerializerAccessor.Context; entity.{p.PropertyName} = !string.IsNullOrEmpty(s) ? (ctx != null ? ({p.TypeFullName})JsonSerializer.Deserialize(s, typeof({p.TypeFullName}), ctx)! : JsonSerializer.Deserialize<{p.TypeFullName}>(s)!) : default!; }}"
                        );
                    }
                }
                else if (p.IsEnum)
                {
                    sb.AppendLine(
                        $"{{ entity.{p.PropertyName} = global::LinKit.Data.DbValues.ReadEnum<{p.TypeFullName.TrimEnd('?')}>(reader, ord_{p.PropertyName}); }}"
                    );
                }
                else
                {
                    // Typed accessors avoid the boxing GetValue + Convert pair; the generated projection path
                    // resolves them per provider with a documented fallback inside DbValues.
                    var accessor = TypedAccessor(cleanType);
                    sb.AppendLine(
                        accessor is null
                            ? $"{{ entity.{p.PropertyName} = ({p.TypeFullName})reader.GetValue(ord_{p.PropertyName}); }}"
                            : $"{{ entity.{p.PropertyName} = global::LinKit.Data.DbValues.{accessor}(reader, ord_{p.PropertyName}); }}"
                    );
                }
                sb.AppendLine($"        }}");
            }

            sb.AppendLine("        return entity;");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>
    /// Maps a CLR type name to the matching typed <c>DbDataReader</c> accessor wrapper in
    /// <c>LinKit.Data.DbValues</c>. Returns null so the caller falls back to a boxed read.
    /// </summary>
    private static string? TypedAccessor(string cleanType) =>
        cleanType switch
        {
            "string" or "String" => "ReadString",
            "int" or "Int32" => "ReadInt32",
            "long" or "Int64" => "ReadInt64",
            "short" or "Int16" => "ReadInt16",
            "byte" or "Byte" => "ReadByte",
            "sbyte" or "SByte" => "ReadSByte",
            "uint" or "UInt32" => "ReadUInt32",
            "ulong" or "UInt64" => "ReadUInt64",
            "ushort" or "UInt16" => "ReadUInt16",
            "bool" or "Boolean" => "ReadBoolean",
            "char" or "Char" => "ReadChar",
            "decimal" or "Decimal" => "ReadDecimal",
            "double" or "Double" => "ReadDouble",
            "float" or "Single" => "ReadSingle",
            "Guid" => "ReadGuid",
            "DateTime" => "ReadDateTime",
            "DateTimeOffset" => "ReadDateTimeOffset",
            "DateOnly" => "ReadDateOnly",
            "TimeOnly" => "ReadTimeOnly",
            "TimeSpan" => "ReadTimeSpan",
            "byte[]" or "Byte[]" => "ReadBytes",
            _ => null,
        };

    private static string GenerateSchemaProvider(
        List<EntityModel> entities,
        string generatedNamespace
    )
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using LinKit.Data;");
        sb.AppendLine();
        sb.AppendLine($"namespace {generatedNamespace};");
        sb.AppendLine();
        sb.AppendLine("public sealed class GeneratedTableSchemaProvider : ITableSchemaProvider");
        sb.AppendLine("{");
        sb.AppendLine(
            "    private static readonly TableSchemaMetadata[] _tables = new TableSchemaMetadata[]"
        );
        sb.AppendLine("    {");

        foreach (var entity in entities)
        {
            var schemaStr = entity.Schema != null ? $"\"{entity.Schema}\"" : "null";
            var commentStr =
                entity.TableComment != null
                    ? $"\"{entity.TableComment.Replace("\"", "\\\"")}\""
                    : "null";

            sb.AppendLine("        new TableSchemaMetadata");
            sb.AppendLine("        {");
            sb.AppendLine($"            TableName = \"{entity.TableName}\",");
            sb.AppendLine($"            Schema = {schemaStr},");
            sb.AppendLine($"            TableComment = {commentStr},");
            sb.AppendLine($"            EntityType = typeof({entity.FullName}),");
            sb.AppendLine("            CheckConstraints = new CheckConstraintMetadata[]");
            sb.AppendLine("            {");
            foreach (var chk in entity.CheckConstraints)
            {
                var chkName = chk.Name != null ? $"\"{chk.Name}\"" : "null";
                sb.AppendLine(
                    $"                new CheckConstraintMetadata {{ SqlExpression = \"{chk.SqlExpression.Replace("\"", "\\\"")}\", Name = {chkName} }},"
                );
            }
            sb.AppendLine("            },");
            sb.AppendLine("            Columns = new ColumnSchemaMetadata[]");
            sb.AppendLine("            {");

            foreach (var p in entity.Properties)
            {
                var customSql = p.CustomSqlType != null ? $"\"{p.CustomSqlType}\"" : "null";
                var idxName = p.IndexName != null ? $"\"{p.IndexName}\"" : "null";
                var maxLen = p.MaxLength.HasValue ? p.MaxLength.Value.ToString() : "null";
                var prec = p.Precision.HasValue ? p.Precision.Value.ToString() : "null";
                var scale = p.Scale.HasValue ? p.Scale.Value.ToString() : "null";
                var defVal =
                    p.DefaultValueSql != null
                        ? $"\"{p.DefaultValueSql.Replace("\"", "\\\"")}\""
                        : "null";
                var comm = p.Comment != null ? $"\"{p.Comment.Replace("\"", "\\\"")}\"" : "null";
                var fkTable =
                    p.ForeignKeyTargetTable != null ? $"\"{p.ForeignKeyTargetTable}\"" : "null";
                var fkCol =
                    p.ForeignKeyTargetColumn != null ? $"\"{p.ForeignKeyTargetColumn}\"" : "null";
                var fkOnDel = p.ForeignKeyOnDelete.HasValue
                    ? $"(OnDeleteAction){p.ForeignKeyOnDelete.Value}"
                    : "null";

                sb.AppendLine("                new ColumnSchemaMetadata");
                sb.AppendLine("                {");
                sb.AppendLine($"                    PropertyName = \"{p.PropertyName}\",");
                sb.AppendLine($"                    ColumnName = \"{p.ColumnName}\",");
                sb.AppendLine($"                    ClrTypeName = \"{p.UnderlyingClrTypeName}\",");
                sb.AppendLine(
                    $"                    IsPrimaryKey = {(p.IsPrimaryKey ? "true" : "false")},"
                );
                sb.AppendLine(
                    $"                    IsAutoIncrement = {(p.IsAutoIncrement ? "true" : "false")},"
                );
                sb.AppendLine(
                    $"                    IsNullable = {(p.IsNullable ? "true" : "false")},"
                );
                sb.AppendLine(
                    $"                    IsIndexed = {(p.IsIndexed ? "true" : "false")},"
                );
                sb.AppendLine(
                    $"                    IsUniqueIndex = {(p.IsUniqueIndex ? "true" : "false")},"
                );
                sb.AppendLine($"                    IndexName = {idxName},");
                sb.AppendLine($"                    CustomSqlType = {customSql},");
                sb.AppendLine($"                    MaxLength = {maxLen},");
                sb.AppendLine(
                    $"                    IsFixedLength = {(p.IsFixedLength ? "true" : "false")},"
                );
                sb.AppendLine($"                    Precision = {prec},");
                sb.AppendLine($"                    Scale = {scale},");
                sb.AppendLine($"                    DefaultValueSql = {defVal},");
                sb.AppendLine(
                    $"                    IsUnicode = {(p.IsUnicode ? "true" : "false")},"
                );
                sb.AppendLine($"                    IsJson = {(p.IsJson ? "true" : "false")},");
                sb.AppendLine($"                    IsEnum = {(p.IsEnum ? "true" : "false")},");
                sb.AppendLine(
                    $"                    IsConcurrencyCheck = {(p.IsConcurrencyCheck ? "true" : "false")},"
                );
                sb.AppendLine($"                    Comment = {comm},");
                sb.AppendLine($"                    ForeignKeyTargetTable = {fkTable},");
                sb.AppendLine($"                    ForeignKeyTargetColumn = {fkCol},");
                sb.AppendLine($"                    ForeignKeyOnDelete = {fkOnDel}");
                sb.AppendLine("                },");
            }

            sb.AppendLine("            },");
            sb.AppendLine("            Indexes = new IndexSchemaMetadata[]");
            sb.AppendLine("            {");
            foreach (var cIdx in entity.CompositeIndexes)
            {
                var colList = string.Join(", ", cIdx.ColumnNames.Select(c => $"\"{c}\""));
                sb.AppendLine(
                    $"                new IndexSchemaMetadata {{ IndexName = \"{cIdx.IndexName}\", ColumnNames = new string[] {{ {colList} }}, IsUnique = {(cIdx.IsUnique ? "true" : "false")} }},"
                );
            }
            sb.AppendLine("            }");
            sb.AppendLine("        },");
        }

        sb.AppendLine("    };");
        sb.AppendLine();
        sb.AppendLine("    public IReadOnlyList<TableSchemaMetadata> GetTables() => _tables;");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string GenerateRepositories(
        List<EntityModel> entities,
        List<RepositoryInterfaceModel> repos,
        string repositoryNamespace
    )
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using System.Data;");
        sb.AppendLine("using System.Data.Common;");
        // Generated code must not depend on the consumer's ImplicitUsings setting.
        sb.AppendLine("using System.Linq;");
        sb.AppendLine("using System.Linq.Expressions;");
        sb.AppendLine("using System.Reflection;");
        sb.AppendLine("using System.Threading;");
        sb.AppendLine("using System.Threading.Tasks;");
        sb.AppendLine("using LinKit.Data;");
        sb.AppendLine("using LinKit.Data.Linq;");
        sb.AppendLine("using System.Text.Json;");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(repositoryNamespace))
        {
            sb.AppendLine($"namespace {repositoryNamespace};");
        }
        sb.AppendLine();

        foreach (var entity in entities)
        {
            var pk = entity.PrimaryKey;
            var pkType = pk?.TypeFullName ?? "global::System.Guid";
            var pkColName = pk?.ColumnName ?? "id";
            var pkPropName = pk?.PropertyName ?? "Id";

            // Find matching custom interface if declared
            var customInterface = repos.FirstOrDefault(r =>
                r.EntityFullName == entity.FullName
                || r.InterfaceFullName == entity.RepositoryInterfaceFullName
            );
            var implementedInterfaces = new List<string>();
            if (entity.RepositoryInterfaceFullName is not null)
                implementedInterfaces.Add(entity.RepositoryInterfaceFullName);
            if (
                customInterface is not null
                && !implementedInterfaces.Contains(
                    customInterface.InterfaceFullName,
                    StringComparer.Ordinal
                )
            )
                implementedInterfaces.Add(customInterface.InterfaceFullName);
            implementedInterfaces.Add($"IRepository<{entity.FullName}, {pkType}>");
            var interfaceInheritance = $": {string.Join(", ", implementedInterfaces)}";

            // ANSI (PostgreSQL, SQLite)
            var allColsAnsi = string.Join(
                ", ",
                entity.Properties.Select(p => $"\\\"{p.ColumnName}\\\"")
            );
            var insertCols = entity.Properties.Where(p => !p.IsAutoIncrement).ToList();
            var autoPk =
                pk != null
                && pk.IsAutoIncrement
                && (pk.TypeFullName == "int" || pk.TypeFullName == "long");
            var insertColNamesAnsi = string.Join(
                ", ",
                insertCols.Select(p => $"\\\"{p.ColumnName}\\\"")
            );
            var insertParamNames = string.Join(", ", insertCols.Select(p => $"@{p.ColumnName}"));
            var updateCols = entity.Properties.Where(p => !p.IsPrimaryKey).ToList();
            var updateSetsAnsi = string.Join(
                ", ",
                updateCols.Select(p => $"\\\"{p.ColumnName}\\\" = @{p.ColumnName}")
            );

            // SQL Server (T-SQL)
            var allColsSql = string.Join(", ", entity.Properties.Select(p => $"[{p.ColumnName}]"));
            var insertColNamesSql = string.Join(", ", insertCols.Select(p => $"[{p.ColumnName}]"));
            var updateSetsSql = string.Join(
                ", ",
                updateCols.Select(p => $"[{p.ColumnName}] = @{p.ColumnName}")
            );

            // MySQL
            var allColsMySql = string.Join(
                ", ",
                entity.Properties.Select(p => $"`{p.ColumnName}`")
            );
            var insertColNamesMySql = string.Join(
                ", ",
                insertCols.Select(p => $"`{p.ColumnName}`")
            );
            var updateSetsMySql = string.Join(
                ", ",
                updateCols.Select(p => $"`{p.ColumnName}` = @{p.ColumnName}")
            );

            // Oracle
            var insertParamNamesOracle = string.Join(
                ", ",
                insertCols.Select(p => $":{p.ColumnName}")
            );
            var updateSetsOracle = string.Join(
                ", ",
                updateCols.Select(p => $"\\\"{p.ColumnName}\\\" = :{p.ColumnName}")
            );

            // Qualify the table with its schema. A schema-qualified table must be rendered as two quoted identifiers
            // ([sales].[Orders], `sales`.`Orders`, "sales"."Orders"); [sales.Orders] would be a single identifier in the
            // default schema.
            string tableSqlServer = string.IsNullOrWhiteSpace(entity.Schema)
                ? "[" + entity.TableName + "]"
                : "[" + entity.Schema + "].[" + entity.TableName + "]";
            string tableMySql = string.IsNullOrWhiteSpace(entity.Schema)
                ? "`" + entity.TableName + "`"
                : "`" + entity.Schema + "`.`" + entity.TableName + "`";
            string tableAnsi = string.IsNullOrWhiteSpace(entity.Schema)
                ? "\\\"" + entity.TableName + "\\\""
                : "\\\"" + entity.Schema + "\\\".\\\"" + entity.TableName + "\\\"";

            sb.AppendLine($"public partial class {entity.Name}Repository {interfaceInheritance}");
            sb.AppendLine("{");
            sb.AppendLine("    private readonly IDbConnectionFactory _factory;");
            sb.AppendLine("    private readonly IUnitOfWork _uow;");
            sb.AppendLine("    internal readonly DatabaseDialect _dialect;");
            sb.AppendLine("    private readonly string _selectByIdSql;");
            sb.AppendLine("    private readonly string _selectListSql;");
            sb.AppendLine("    private readonly string _pagedCountSql;");
            sb.AppendLine("    private readonly string _pagedItemsSql;");
            sb.AppendLine("    private readonly string _insertSql;");
            sb.AppendLine("    private readonly string _updateSql;");
            sb.AppendLine("    private readonly string _deleteSql;");
            sb.AppendLine("    private readonly string _countSql;");
            sb.AppendLine("    private readonly string _existsSql;");
            sb.AppendLine();
            sb.AppendLine(
                "    private static readonly Dictionary<string, string> _propertyToColumn = new(StringComparer.OrdinalIgnoreCase)"
            );
            sb.AppendLine("    {");
            foreach (var prop in entity.Properties)
            {
                sb.AppendLine($"        {{ \"{prop.PropertyName}\", \"{prop.ColumnName}\" }},");
            }
            sb.AppendLine("    };");
            sb.AppendLine();
            sb.AppendLine(
                $"    public {entity.Name}Repository(IDbConnectionFactory factory, IUnitOfWork uow)"
            );
            sb.AppendLine("    {");
            sb.AppendLine("        _factory = factory;");
            sb.AppendLine("        _uow = uow;");
            sb.AppendLine("        _dialect = factory.Dialect;");
            bool hasSoftDelete = !string.IsNullOrEmpty(entity.SoftDeleteColumn);
            string softCol = entity.SoftDeleteColumn ?? "DeletedAt";

            sb.AppendLine("        switch (_dialect)");
            sb.AppendLine("        {");
            sb.AppendLine("            case DatabaseDialect.SqlServer:");
            if (hasSoftDelete)
            {
                sb.AppendLine(
                    $"                _selectByIdSql = \"SELECT TOP 1 {allColsSql} FROM {tableSqlServer} WHERE [{pkColName}] = @id AND [{softCol}] IS NULL;\";"
                );
                sb.AppendLine(
                    $"                _selectListSql = \"SELECT {allColsSql} FROM {tableSqlServer} WHERE [{softCol}] IS NULL ORDER BY [{pkColName}] ASC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;\";"
                );
                sb.AppendLine(
                    $"                _pagedCountSql = \"SELECT COUNT(*) FROM {tableSqlServer} WHERE [{softCol}] IS NULL;\";"
                );
                sb.AppendLine(
                    $"                _pagedItemsSql = \"SELECT {allColsSql} FROM {tableSqlServer} WHERE [{softCol}] IS NULL ORDER BY [{pkColName}] ASC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;\";"
                );
                sb.AppendLine(
                    $"                _deleteSql = \"UPDATE {tableSqlServer} SET [{softCol}] = SYSUTCDATETIME() WHERE [{pkColName}] = @id;\";"
                );
                sb.AppendLine(
                    $"                _countSql = \"SELECT COUNT(*) FROM {tableSqlServer} WHERE [{softCol}] IS NULL;\";"
                );
                sb.AppendLine(
                    $"                _existsSql = \"SELECT TOP 1 1 FROM {tableSqlServer} WHERE [{pkColName}] = @id AND [{softCol}] IS NULL;\";"
                );
            }
            else
            {
                sb.AppendLine(
                    $"                _selectByIdSql = \"SELECT TOP 1 {allColsSql} FROM {tableSqlServer} WHERE [{pkColName}] = @id;\";"
                );
                sb.AppendLine(
                    $"                _selectListSql = \"SELECT {allColsSql} FROM {tableSqlServer} ORDER BY [{pkColName}] ASC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;\";"
                );
                sb.AppendLine(
                    $"                _pagedCountSql = \"SELECT COUNT(*) FROM {tableSqlServer};\";"
                );
                sb.AppendLine(
                    $"                _pagedItemsSql = \"SELECT {allColsSql} FROM {tableSqlServer} ORDER BY [{pkColName}] ASC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;\";"
                );
                sb.AppendLine(
                    $"                _deleteSql = \"DELETE FROM {tableSqlServer} WHERE [{pkColName}] = @id;\";"
                );
                sb.AppendLine(
                    $"                _countSql = \"SELECT COUNT(*) FROM {tableSqlServer};\";"
                );
                sb.AppendLine(
                    $"                _existsSql = \"SELECT TOP 1 1 FROM {tableSqlServer} WHERE [{pkColName}] = @id;\";"
                );
            }
            sb.AppendLine(
                $"                _insertSql = \"INSERT INTO {tableSqlServer} ({insertColNamesSql}){(autoPk ? " OUTPUT INSERTED.[" + pkColName + "]" : "")} VALUES ({insertParamNames});\";"
            );
            sb.AppendLine(
                $"                _updateSql = \"UPDATE {tableSqlServer} SET {updateSetsSql} WHERE [{pkColName}] = @id;\";"
            );
            sb.AppendLine("                break;");
            sb.AppendLine("            case DatabaseDialect.MySql:");
            if (hasSoftDelete)
            {
                sb.AppendLine(
                    $"                _selectByIdSql = \"SELECT {allColsMySql} FROM {tableMySql} WHERE `{pkColName}` = @id AND `{softCol}` IS NULL LIMIT 1;\";"
                );
                sb.AppendLine(
                    $"                _selectListSql = \"SELECT {allColsMySql} FROM {tableMySql} WHERE `{softCol}` IS NULL ORDER BY `{pkColName}` ASC LIMIT @take OFFSET @skip;\";"
                );
                sb.AppendLine(
                    $"                _pagedCountSql = \"SELECT COUNT(*) FROM {tableMySql} WHERE `{softCol}` IS NULL;\";"
                );
                sb.AppendLine(
                    $"                _pagedItemsSql = \"SELECT {allColsMySql} FROM {tableMySql} WHERE `{softCol}` IS NULL ORDER BY `{pkColName}` ASC LIMIT @take OFFSET @skip;\";"
                );
                sb.AppendLine(
                    $"                _deleteSql = \"UPDATE {tableMySql} SET `{softCol}` = CURRENT_TIMESTAMP WHERE `{pkColName}` = @id;\";"
                );
                sb.AppendLine(
                    $"                _countSql = \"SELECT COUNT(*) FROM {tableMySql} WHERE `{softCol}` IS NULL;\";"
                );
                sb.AppendLine(
                    $"                _existsSql = \"SELECT 1 FROM {tableMySql} WHERE `{pkColName}` = @id AND `{softCol}` IS NULL LIMIT 1;\";"
                );
            }
            else
            {
                sb.AppendLine(
                    $"                _selectByIdSql = \"SELECT {allColsMySql} FROM {tableMySql} WHERE `{pkColName}` = @id LIMIT 1;\";"
                );
                sb.AppendLine(
                    $"                _selectListSql = \"SELECT {allColsMySql} FROM {tableMySql} ORDER BY `{pkColName}` ASC LIMIT @take OFFSET @skip;\";"
                );
                sb.AppendLine(
                    $"                _pagedCountSql = \"SELECT COUNT(*) FROM {tableMySql};\";"
                );
                sb.AppendLine(
                    $"                _pagedItemsSql = \"SELECT {allColsMySql} FROM {tableMySql} ORDER BY `{pkColName}` ASC LIMIT @take OFFSET @skip;\";"
                );
                sb.AppendLine(
                    $"                _deleteSql = \"DELETE FROM {tableMySql} WHERE `{pkColName}` = @id;\";"
                );
                sb.AppendLine(
                    $"                _countSql = \"SELECT COUNT(*) FROM {tableMySql};\";"
                );
                sb.AppendLine(
                    $"                _existsSql = \"SELECT 1 FROM {tableMySql} WHERE `{pkColName}` = @id LIMIT 1;\";"
                );
            }
            sb.AppendLine(
                $"                _insertSql = \"INSERT INTO {tableMySql} ({insertColNamesMySql}) VALUES ({insertParamNames});{(autoPk ? " SELECT LAST_INSERT_ID();" : "")}\";"
            );
            sb.AppendLine(
                $"                _updateSql = \"UPDATE {tableMySql} SET {updateSetsMySql} WHERE `{pkColName}` = @id;\";"
            );
            sb.AppendLine("                break;");
            sb.AppendLine("            case DatabaseDialect.Oracle:");
            if (hasSoftDelete)
            {
                sb.AppendLine(
                    $"                _selectByIdSql = \"SELECT {allColsAnsi} FROM {tableAnsi} WHERE \\\"{pkColName}\\\" = :id AND \\\"{softCol}\\\" IS NULL FETCH FIRST 1 ROWS ONLY;\";"
                );
                sb.AppendLine(
                    $"                _selectListSql = \"SELECT {allColsAnsi} FROM {tableAnsi} WHERE \\\"{softCol}\\\" IS NULL ORDER BY \\\"{pkColName}\\\" ASC OFFSET :skip ROWS FETCH NEXT :take ROWS ONLY;\";"
                );
                sb.AppendLine(
                    $"                _pagedCountSql = \"SELECT COUNT(*) FROM {tableAnsi} WHERE \\\"{softCol}\\\" IS NULL;\";"
                );
                sb.AppendLine(
                    $"                _pagedItemsSql = \"SELECT {allColsAnsi} FROM {tableAnsi} WHERE \\\"{softCol}\\\" IS NULL ORDER BY \\\"{pkColName}\\\" ASC OFFSET :skip ROWS FETCH NEXT :take ROWS ONLY;\";"
                );
                sb.AppendLine(
                    $"                _deleteSql = \"UPDATE {tableAnsi} SET \\\"{softCol}\\\" = CURRENT_TIMESTAMP WHERE \\\"{pkColName}\\\" = :id;\";"
                );
                sb.AppendLine(
                    $"                _countSql = \"SELECT COUNT(*) FROM {tableAnsi} WHERE \\\"{softCol}\\\" IS NULL;\";"
                );
                sb.AppendLine(
                    $"                _existsSql = \"SELECT 1 FROM {tableAnsi} WHERE \\\"{pkColName}\\\" = :id AND \\\"{softCol}\\\" IS NULL FETCH FIRST 1 ROWS ONLY;\";"
                );
            }
            else
            {
                sb.AppendLine(
                    $"                _selectByIdSql = \"SELECT {allColsAnsi} FROM {tableAnsi} WHERE \\\"{pkColName}\\\" = :id FETCH FIRST 1 ROWS ONLY;\";"
                );
                sb.AppendLine(
                    $"                _selectListSql = \"SELECT {allColsAnsi} FROM {tableAnsi} ORDER BY \\\"{pkColName}\\\" ASC OFFSET :skip ROWS FETCH NEXT :take ROWS ONLY;\";"
                );
                sb.AppendLine(
                    $"                _pagedCountSql = \"SELECT COUNT(*) FROM {tableAnsi};\";"
                );
                sb.AppendLine(
                    $"                _pagedItemsSql = \"SELECT {allColsAnsi} FROM {tableAnsi} ORDER BY \\\"{pkColName}\\\" ASC OFFSET :skip ROWS FETCH NEXT :take ROWS ONLY;\";"
                );
                sb.AppendLine(
                    $"                _deleteSql = \"DELETE FROM {tableAnsi} WHERE \\\"{pkColName}\\\" = :id;\";"
                );
                sb.AppendLine(
                    $"                _countSql = \"SELECT COUNT(*) FROM {tableAnsi};\";"
                );
                sb.AppendLine(
                    $"                _existsSql = \"SELECT 1 FROM {tableAnsi} WHERE \\\"{pkColName}\\\" = :id FETCH FIRST 1 ROWS ONLY;\";"
                );
            }
            sb.AppendLine(
                $"                _insertSql = \"INSERT INTO {tableAnsi} ({insertColNamesAnsi}) VALUES ({insertParamNamesOracle}){(autoPk ? " RETURNING \\\"" + pkColName + "\\\" INTO :lkid" : "")}\";"
            );
            sb.AppendLine(
                $"                _updateSql = \"UPDATE {tableAnsi} SET {updateSetsOracle} WHERE \\\"{pkColName}\\\" = :id;\";"
            );
            sb.AppendLine("                break;");
            sb.AppendLine("            default: // Sqlite, PostgreSql (ANSI standard)");
            if (hasSoftDelete)
            {
                sb.AppendLine(
                    $"                _selectByIdSql = \"SELECT {allColsAnsi} FROM {tableAnsi} WHERE \\\"{pkColName}\\\" = @id AND \\\"{softCol}\\\" IS NULL LIMIT 1;\";"
                );
                sb.AppendLine(
                    $"                _selectListSql = \"SELECT {allColsAnsi} FROM {tableAnsi} WHERE \\\"{softCol}\\\" IS NULL ORDER BY \\\"{pkColName}\\\" ASC LIMIT @take OFFSET @skip;\";"
                );
                sb.AppendLine(
                    $"                _pagedCountSql = \"SELECT COUNT(*) FROM {tableAnsi} WHERE \\\"{softCol}\\\" IS NULL;\";"
                );
                sb.AppendLine(
                    $"                _pagedItemsSql = \"SELECT {allColsAnsi} FROM {tableAnsi} WHERE \\\"{softCol}\\\" IS NULL ORDER BY \\\"{pkColName}\\\" ASC LIMIT @take OFFSET @skip;\";"
                );
                sb.AppendLine(
                    $"                _deleteSql = \"UPDATE {tableAnsi} SET \\\"{softCol}\\\" = CURRENT_TIMESTAMP WHERE \\\"{pkColName}\\\" = @id;\";"
                );
                sb.AppendLine(
                    $"                _countSql = \"SELECT COUNT(*) FROM {tableAnsi} WHERE \\\"{softCol}\\\" IS NULL;\";"
                );
                sb.AppendLine(
                    $"                _existsSql = \"SELECT 1 FROM {tableAnsi} WHERE \\\"{pkColName}\\\" = @id AND \\\"{softCol}\\\" IS NULL LIMIT 1;\";"
                );
            }
            else
            {
                sb.AppendLine(
                    $"                _selectByIdSql = \"SELECT {allColsAnsi} FROM {tableAnsi} WHERE \\\"{pkColName}\\\" = @id LIMIT 1;\";"
                );
                sb.AppendLine(
                    $"                _selectListSql = \"SELECT {allColsAnsi} FROM {tableAnsi} ORDER BY \\\"{pkColName}\\\" ASC LIMIT @take OFFSET @skip;\";"
                );
                sb.AppendLine(
                    $"                _pagedCountSql = \"SELECT COUNT(*) FROM {tableAnsi};\";"
                );
                sb.AppendLine(
                    $"                _pagedItemsSql = \"SELECT {allColsAnsi} FROM {tableAnsi} ORDER BY \\\"{pkColName}\\\" ASC LIMIT @take OFFSET @skip;\";"
                );
                sb.AppendLine(
                    $"                _deleteSql = \"DELETE FROM {tableAnsi} WHERE \\\"{pkColName}\\\" = @id;\";"
                );
                sb.AppendLine(
                    $"                _countSql = \"SELECT COUNT(*) FROM {tableAnsi};\";"
                );
                sb.AppendLine(
                    $"                _existsSql = \"SELECT 1 FROM {tableAnsi} WHERE \\\"{pkColName}\\\" = @id LIMIT 1;\";"
                );
            }
            sb.AppendLine(
                $"                _insertSql = \"INSERT INTO {tableAnsi} ({insertColNamesAnsi}) VALUES ({insertParamNames}){(autoPk ? " RETURNING \\\"" + pkColName + "\\\"" : "")};\";"
            );
            sb.AppendLine(
                $"                _updateSql = \"UPDATE {tableAnsi} SET {updateSetsAnsi} WHERE \\\"{pkColName}\\\" = @id;\";"
            );
            sb.AppendLine("                break;");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine(
                "    private string ParamName(string name) => _dialect == DatabaseDialect.Oracle ? \":\" + name : \"@\" + name;"
            );
            sb.AppendLine(
                "    // Oracle stores Guid as VARCHAR2(36) and its driver cannot bind Guid parameters."
            );
            sb.AppendLine(
                "    private object DbValue(object? value) => value is null ? DBNull.Value : (value is Guid guid && _dialect == DatabaseDialect.Oracle ? guid.ToString() : value);"
            );
            sb.AppendLine();

            // Helper to get connection and transaction
            sb.AppendLine(
                "    private async ValueTask<(DbConnection Connection, DbTransaction? Transaction, bool ShouldDispose)> GetConnectionAsync(CancellationToken ct)"
            );
            sb.AppendLine("    {");
            sb.AppendLine("        if (_uow.CurrentTransaction != null)");
            sb.AppendLine("        {");
            sb.AppendLine(
                "            return (_uow.CurrentTransaction.Connection!, _uow.CurrentTransaction, false);"
            );
            sb.AppendLine("        }");
            sb.AppendLine("        var conn = await _factory.CreateConnectionAsync(ct);");
            sb.AppendLine(
                "        if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);"
            );
            sb.AppendLine("        return (conn, null, true);");
            sb.AppendLine("    }");
            sb.AppendLine();

            // Helper to attach dynamic parameters
            sb.AppendLine("    internal void AttachParameters(DbCommand cmd, object? parameters)");
            sb.AppendLine("    {");
            sb.AppendLine("        if (parameters == null) return;");
            sb.AppendLine("        if (parameters is IEnumerable<DbParameter> dbParams)");
            sb.AppendLine("        {");
            sb.AppendLine("            foreach (var p in dbParams) cmd.Parameters.Add(p);");
            sb.AppendLine("            return;");
            sb.AppendLine("        }");
            sb.AppendLine(
                "        var prefix = _dialect == DatabaseDialect.Oracle ? \":\" : \"@\";"
            );
            sb.AppendLine(
                "        if (parameters is IEnumerable<KeyValuePair<string, object?>> kvpParams)"
            );
            sb.AppendLine("        {");
            sb.AppendLine("            foreach (var kvp in kvpParams)");
            sb.AppendLine("            {");
            sb.AppendLine("                var p = cmd.CreateParameter();");
            sb.AppendLine("                var key = kvp.Key.TrimStart('@', ':');");
            sb.AppendLine("                p.ParameterName = prefix + key;");
            sb.AppendLine("                p.Value = DbValue(kvp.Value);");
            sb.AppendLine("                cmd.Parameters.Add(p);");
            sb.AppendLine("            }");
            sb.AppendLine("            return;");
            sb.AppendLine("        }");
            sb.AppendLine(
                "        if (parameters is IEnumerable<(string Name, object? Value)> tupleParams)"
            );
            sb.AppendLine("        {");
            sb.AppendLine("            foreach (var item in tupleParams)");
            sb.AppendLine("            {");
            sb.AppendLine("                var p = cmd.CreateParameter();");
            sb.AppendLine("                var key = item.Name.TrimStart('@', ':');");
            sb.AppendLine("                p.ParameterName = prefix + key;");
            sb.AppendLine("                p.Value = DbValue(item.Value);");
            sb.AppendLine("                cmd.Parameters.Add(p);");
            sb.AppendLine("            }");
            sb.AppendLine("            return;");
            sb.AppendLine("        }");
            sb.AppendLine(
                "        // Native AOT: reflection on anonymous/POCO types is NOT supported."
            );
            sb.AppendLine(
                "        // Use IEnumerable<(string Name, object? Value)>, Dictionary<string, object?>, or IEnumerable<DbParameter>."
            );
            sb.AppendLine("        throw new NotSupportedException(");
            sb.AppendLine(
                "            $\"AttachParameters: parameter type '{parameters?.GetType().Name}' is not supported in AOT mode. \""
            );
            sb.AppendLine(
                "            + \"Use IEnumerable<(string Name, object? Value)>, Dictionary<string, object?>, or IEnumerable<DbParameter>.\");"
            );
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine(
                $"    public async Task<{entity.FullName}?> GetByIdAsync({pkType} id, CancellationToken ct = default)"
            );
            sb.AppendLine("    {");
            sb.AppendLine("        var (conn, tx, shouldDispose) = await GetConnectionAsync(ct);");
            sb.AppendLine("        try");
            sb.AppendLine("        {");
            sb.AppendLine("            await using var cmd = conn.CreateCommand();");
            sb.AppendLine("            cmd.Transaction = tx;");
            sb.AppendLine("            cmd.CommandText = _selectByIdSql;");
            sb.AppendLine("            var p = cmd.CreateParameter();");
            sb.AppendLine("            p.ParameterName = ParamName(\"id\");");
            sb.AppendLine("            p.Value = DbValue(id);");
            sb.AppendLine("            cmd.Parameters.Add(p);");
            sb.AppendLine();
            sb.AppendLine("            await using var reader = await cmd.ExecuteReaderAsync(ct);");
            sb.AppendLine(
                $"            return await reader.ReadAsync(ct) ? reader.Read{entity.Name}() : null;"
            );
            sb.AppendLine("        }");
            sb.AppendLine("        finally");
            sb.AppendLine("        {");
            sb.AppendLine("            if (shouldDispose) await conn.DisposeAsync();");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine(
                $"    public async Task<List<{entity.FullName}>> ListAsync(int skip = 0, int take = 100, CancellationToken ct = default)"
            );
            sb.AppendLine("    {");
            sb.AppendLine("        var (conn, tx, shouldDispose) = await GetConnectionAsync(ct);");
            sb.AppendLine("        try");
            sb.AppendLine("        {");
            sb.AppendLine("            await using var cmd = conn.CreateCommand();");
            sb.AppendLine("            cmd.Transaction = tx;");
            sb.AppendLine("            cmd.CommandText = _selectListSql;");
            sb.AppendLine(
                "            var pTake = cmd.CreateParameter(); pTake.ParameterName = ParamName(\"take\"); pTake.Value = take; cmd.Parameters.Add(pTake);"
            );
            sb.AppendLine(
                "            var pSkip = cmd.CreateParameter(); pSkip.ParameterName = ParamName(\"skip\"); pSkip.Value = skip; cmd.Parameters.Add(pSkip);"
            );
            sb.AppendLine();
            sb.AppendLine($"            var list = new List<{entity.FullName}>();");
            sb.AppendLine("            await using var reader = await cmd.ExecuteReaderAsync(ct);");
            sb.AppendLine($"            var ords = reader.{entity.Name}Ordinals();");
            sb.AppendLine("            while (await reader.ReadAsync(ct))");
            sb.AppendLine("            {");
            sb.AppendLine($"                list.Add(reader.Read{entity.Name}(ords));");
            sb.AppendLine("            }");
            sb.AppendLine("            return list;");
            sb.AppendLine("        }");
            sb.AppendLine("        finally");
            sb.AppendLine("        {");
            sb.AppendLine("            if (shouldDispose) await conn.DisposeAsync();");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine(
                $"    public async Task<PagedResult<{entity.FullName}>> GetPagedAsync(int pageNumber, int pageSize, CancellationToken ct = default)"
            );
            sb.AppendLine("    {");
            sb.AppendLine("        if (pageNumber < 1) pageNumber = 1;");
            sb.AppendLine("        if (pageSize < 1) pageSize = 10;");
            sb.AppendLine("        int skip = checked((pageNumber - 1) * pageSize);");
            sb.AppendLine("        var (conn, tx, shouldDispose) = await GetConnectionAsync(ct);");
            sb.AppendLine("        try");
            sb.AppendLine("        {");
            sb.AppendLine("            await using var countCmd = conn.CreateCommand();");
            sb.AppendLine("            countCmd.Transaction = tx;");
            sb.AppendLine("            countCmd.CommandText = _pagedCountSql;");
            sb.AppendLine("            var totalObj = await countCmd.ExecuteScalarAsync(ct);");
            sb.AppendLine("            long totalCount = Convert.ToInt64(totalObj);");
            sb.AppendLine();
            sb.AppendLine("            await using var cmd = conn.CreateCommand();");
            sb.AppendLine("            cmd.Transaction = tx;");
            sb.AppendLine("            cmd.CommandText = _pagedItemsSql;");
            sb.AppendLine(
                "            var pTake = cmd.CreateParameter(); pTake.ParameterName = ParamName(\"take\"); pTake.Value = pageSize; cmd.Parameters.Add(pTake);"
            );
            sb.AppendLine(
                "            var pSkip = cmd.CreateParameter(); pSkip.ParameterName = ParamName(\"skip\"); pSkip.Value = skip; cmd.Parameters.Add(pSkip);"
            );
            sb.AppendLine();
            sb.AppendLine($"            var items = new List<{entity.FullName}>();");
            sb.AppendLine("            await using var reader = await cmd.ExecuteReaderAsync(ct);");
            sb.AppendLine($"            var ords = reader.{entity.Name}Ordinals();");
            sb.AppendLine("            while (await reader.ReadAsync(ct))");
            sb.AppendLine("            {");
            sb.AppendLine($"                items.Add(reader.Read{entity.Name}(ords));");
            sb.AppendLine("            }");
            sb.AppendLine();
            sb.AppendLine($"            return new PagedResult<{entity.FullName}>");
            sb.AppendLine("            {");
            sb.AppendLine("                Items = items,");
            sb.AppendLine("                TotalCount = totalCount,");
            sb.AppendLine("                PageNumber = pageNumber,");
            sb.AppendLine("                PageSize = pageSize");
            sb.AppendLine("            };");
            sb.AppendLine("        }");
            sb.AppendLine("        finally");
            sb.AppendLine("        {");
            sb.AppendLine("            if (shouldDispose) await conn.DisposeAsync();");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine(
                $"    public async Task InsertAsync({entity.FullName} entity, CancellationToken ct = default)"
            );
            sb.AppendLine("    {");
            sb.AppendLine("        var (conn, tx, shouldDispose) = await GetConnectionAsync(ct);");
            sb.AppendLine("        try");
            sb.AppendLine("        {");
            sb.AppendLine("            await using var cmd = conn.CreateCommand();");
            sb.AppendLine("            cmd.Transaction = tx;");
            sb.AppendLine("            cmd.CommandText = _insertSql;");
            sb.AppendLine();
            foreach (var col in insertCols)
            {
                sb.AppendLine("            {");
                sb.AppendLine("                var p = cmd.CreateParameter();");
                sb.AppendLine(
                    $"                p.ParameterName = ParamName(\"{col.ColumnName}\");"
                );
                if (col.IsJson)
                {
                    if (!string.IsNullOrEmpty(col.JsonContextTypeFullName))
                    {
                        sb.AppendLine(
                            $"                p.Value = entity.{col.PropertyName} != null ? JsonSerializer.Serialize(entity.{col.PropertyName}, typeof({col.TypeFullName}), {col.JsonContextTypeFullName}.Default) : DBNull.Value;"
                        );
                    }
                    else
                    {
                        sb.AppendLine(
                            $"                var jsonCtx = LinKitDataJsonSerializerAccessor.Context;"
                        );
                        sb.AppendLine(
                            $"                p.Value = entity.{col.PropertyName} != null ? (jsonCtx != null ? JsonSerializer.Serialize(entity.{col.PropertyName}, typeof({col.TypeFullName}), jsonCtx) : JsonSerializer.Serialize(entity.{col.PropertyName})) : DBNull.Value;"
                        );
                    }
                }
                else if (col.IsEnum)
                {
                    sb.AppendLine($"                p.Value = (int)entity.{col.PropertyName};");
                }
                else
                {
                    sb.AppendLine($"                p.Value = DbValue(entity.{col.PropertyName});");
                }
                sb.AppendLine("                cmd.Parameters.Add(p);");
                sb.AppendLine("            }");
            }
            sb.AppendLine();
            if (autoPk)
            {
                var convert = pk!.TypeFullName == "long" ? "Convert.ToInt64" : "Convert.ToInt32";
                sb.AppendLine("            if (_dialect == DatabaseDialect.Oracle)");
                sb.AppendLine("            {");
                sb.AppendLine("                var idParam = cmd.CreateParameter();");
                sb.AppendLine("                idParam.ParameterName = \":lkid\";");
                sb.AppendLine("                idParam.Direction = ParameterDirection.Output;");
                sb.AppendLine(
                    $"                idParam.DbType = {(pk.TypeFullName == "long" ? "DbType.Int64" : "DbType.Int32")};"
                );
                sb.AppendLine("                cmd.Parameters.Add(idParam);");
                sb.AppendLine("                await cmd.ExecuteNonQueryAsync(ct);");
                sb.AppendLine($"                entity.{pkPropName} = {convert}(idParam.Value);");
                sb.AppendLine("            }");
                sb.AppendLine("            else");
                sb.AppendLine("            {");
                sb.AppendLine(
                    "                var generatedId = await cmd.ExecuteScalarAsync(ct);"
                );
                sb.AppendLine(
                    $"                if (generatedId != null && generatedId != DBNull.Value) entity.{pkPropName} = {convert}(generatedId);"
                );
                sb.AppendLine("            }");
            }
            else
            {
                sb.AppendLine("            await cmd.ExecuteNonQueryAsync(ct);");
            }
            sb.AppendLine("        }");
            sb.AppendLine("        finally");
            sb.AppendLine("        {");
            sb.AppendLine("            if (shouldDispose) await conn.DisposeAsync();");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();

            // InsertRangeAsync — Batch INSERT with dynamic batch size to respect SQL parameter limits (< 2100)
            int maxInsertBatch = Math.Max(1, Math.Min(500, 2000 / Math.Max(1, insertCols.Count)));
            sb.AppendLine(
                $"    public async Task InsertRangeAsync(IEnumerable<{entity.FullName}> entities, CancellationToken ct = default)"
            );
            sb.AppendLine("    {");
            if (autoPk)
            {
                // Identity keys must be written back to each entity, so rows are inserted one by one.
                sb.AppendLine(
                    "        foreach (var item in entities) await InsertAsync(item, ct);"
                );
                sb.AppendLine("    }");
            }
            else
            {
                sb.AppendLine("        if (_dialect == DatabaseDialect.Oracle)");
                sb.AppendLine("        {");
                sb.AppendLine(
                    "            foreach (var item in entities) await InsertAsync(item, ct);"
                );
                sb.AppendLine("            return;");
                sb.AppendLine("        }");
                sb.AppendLine(
                    $"        var batch = new List<{entity.FullName}>({maxInsertBatch});"
                );
                sb.AppendLine("        foreach (var item in entities)");
                sb.AppendLine("        {");
                sb.AppendLine("            batch.Add(item);");
                sb.AppendLine(
                    $"            if (batch.Count >= {maxInsertBatch}) {{ await InsertBatchAsync(batch, ct); batch.Clear(); }}"
                );
                sb.AppendLine("        }");
                sb.AppendLine("        if (batch.Count > 0) await InsertBatchAsync(batch, ct);");
                sb.AppendLine("    }");
            }
            sb.AppendLine();
            sb.AppendLine(
                $"    private async Task InsertBatchAsync(List<{entity.FullName}> items, CancellationToken ct)"
            );
            sb.AppendLine("    {");
            sb.AppendLine("        if (items.Count == 0) return;");
            sb.AppendLine("        var (conn, tx, shouldDispose) = await GetConnectionAsync(ct);");
            sb.AppendLine("        try");
            sb.AppendLine("        {");
            sb.AppendLine("            await using var cmd = conn.CreateCommand();");
            sb.AppendLine("            cmd.Transaction = tx;");
            sb.AppendLine("            var sqlSb = new System.Text.StringBuilder();");

            // Build dialect-aware table + column prefix once
            string batchColsSql = string.Join(", ", insertCols.Select(p => $"[{p.ColumnName}]"));
            string batchColsAnsi = string.Join(
                ", ",
                insertCols.Select(p => $"\\\"{p.ColumnName}\\\"")
            );
            string batchColsMySql = string.Join(", ", insertCols.Select(p => $"`{p.ColumnName}`"));
            sb.AppendLine("            string tablePrefix = _dialect switch");
            sb.AppendLine("            {");
            sb.AppendLine(
                $"                DatabaseDialect.SqlServer => \"INSERT INTO {tableSqlServer} ({batchColsSql}) VALUES \","
            );
            sb.AppendLine(
                $"                DatabaseDialect.MySql => \"INSERT INTO {tableMySql} ({batchColsMySql}) VALUES \","
            );
            sb.AppendLine(
                $"                _ => \"INSERT INTO {tableAnsi} ({batchColsAnsi}) VALUES \""
            );
            sb.AppendLine("            };");
            sb.AppendLine("            sqlSb.Append(tablePrefix);");
            sb.AppendLine("            for (int row = 0; row < items.Count; row++)");
            sb.AppendLine("            {");
            sb.AppendLine("                if (row > 0) sqlSb.Append(',');");
            string rowParams = string.Join(
                ", ",
                insertCols.Select(p => "\" + ParamName(\"" + p.ColumnName + "\" + row) + \"")
            );
            sb.AppendLine($"                sqlSb.Append('(');");
            for (int ci = 0; ci < insertCols.Count; ci++)
            {
                var col = insertCols[ci];
                if (ci > 0)
                    sb.AppendLine("                sqlSb.Append(',');");
                sb.AppendLine(
                    $"                sqlSb.Append(ParamName(\"{col.ColumnName}\" + row));"
                );
            }
            sb.AppendLine("                sqlSb.Append(')');");
            sb.AppendLine("                var rowItem = items[row];");
            foreach (var col in insertCols)
            {
                sb.AppendLine("                {");
                sb.AppendLine("                    var p = cmd.CreateParameter();");
                sb.AppendLine(
                    $"                    p.ParameterName = ParamName(\"{col.ColumnName}\" + row);"
                );
                if (col.IsJson)
                {
                    if (!string.IsNullOrEmpty(col.JsonContextTypeFullName))
                        sb.AppendLine(
                            $"                    p.Value = rowItem.{col.PropertyName} != null ? JsonSerializer.Serialize(rowItem.{col.PropertyName}, typeof({col.TypeFullName}), {col.JsonContextTypeFullName}.Default) : (object)DBNull.Value;"
                        );
                    else
                        sb.AppendLine(
                            $"                    {{ var jctx = LinKitDataJsonSerializerAccessor.Context; p.Value = rowItem.{col.PropertyName} != null ? (jctx != null ? JsonSerializer.Serialize(rowItem.{col.PropertyName}, typeof({col.TypeFullName}), jctx) : JsonSerializer.Serialize(rowItem.{col.PropertyName})) : (object)DBNull.Value; }}"
                        );
                }
                else if (col.IsEnum)
                    sb.AppendLine(
                        $"                    p.Value = (int)rowItem.{col.PropertyName};"
                    );
                else
                    sb.AppendLine(
                        $"                    p.Value = DbValue(rowItem.{col.PropertyName});"
                    );
                sb.AppendLine("                    cmd.Parameters.Add(p);");
                sb.AppendLine("                }");
            }
            sb.AppendLine("            }");
            sb.AppendLine("            cmd.CommandText = sqlSb.ToString() + \";\";");
            sb.AppendLine("            await cmd.ExecuteNonQueryAsync(ct);");
            sb.AppendLine("        }");
            sb.AppendLine("        finally");
            sb.AppendLine("        {");
            sb.AppendLine("            if (shouldDispose) await conn.DisposeAsync();");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine(
                $"    public async Task UpdateAsync({entity.FullName} entity, CancellationToken ct = default)"
            );
            sb.AppendLine("    {");
            sb.AppendLine("        var (conn, tx, shouldDispose) = await GetConnectionAsync(ct);");
            sb.AppendLine("        try");
            sb.AppendLine("        {");
            sb.AppendLine("            await using var cmd = conn.CreateCommand();");
            sb.AppendLine("            cmd.Transaction = tx;");
            sb.AppendLine("            cmd.CommandText = _updateSql;");
            sb.AppendLine();
            foreach (var col in updateCols)
            {
                sb.AppendLine("            {");
                sb.AppendLine("                var p = cmd.CreateParameter();");
                sb.AppendLine(
                    $"                p.ParameterName = ParamName(\"{col.ColumnName}\");"
                );
                if (col.IsJson)
                {
                    if (!string.IsNullOrEmpty(col.JsonContextTypeFullName))
                    {
                        sb.AppendLine(
                            $"                p.Value = entity.{col.PropertyName} != null ? JsonSerializer.Serialize(entity.{col.PropertyName}, typeof({col.TypeFullName}), {col.JsonContextTypeFullName}.Default) : DBNull.Value;"
                        );
                    }
                    else
                    {
                        sb.AppendLine(
                            $"                var jsonCtx = LinKitDataJsonSerializerAccessor.Context;"
                        );
                        sb.AppendLine(
                            $"                p.Value = entity.{col.PropertyName} != null ? (jsonCtx != null ? JsonSerializer.Serialize(entity.{col.PropertyName}, typeof({col.TypeFullName}), jsonCtx) : JsonSerializer.Serialize(entity.{col.PropertyName})) : DBNull.Value;"
                        );
                    }
                }
                else if (col.IsEnum)
                {
                    sb.AppendLine($"                p.Value = (int)entity.{col.PropertyName};");
                }
                else
                {
                    sb.AppendLine($"                p.Value = DbValue(entity.{col.PropertyName});");
                }
                sb.AppendLine("                cmd.Parameters.Add(p);");
                sb.AppendLine("            }");
            }
            sb.AppendLine("            {");
            sb.AppendLine("                var p = cmd.CreateParameter();");
            sb.AppendLine("                p.ParameterName = ParamName(\"id\");");
            sb.AppendLine($"                p.Value = DbValue(entity.{pkPropName});");
            sb.AppendLine("                cmd.Parameters.Add(p);");
            sb.AppendLine("            }");
            sb.AppendLine();
            sb.AppendLine("            await cmd.ExecuteNonQueryAsync(ct);");
            sb.AppendLine("        }");
            sb.AppendLine("        finally");
            sb.AppendLine("        {");
            sb.AppendLine("            if (shouldDispose) await conn.DisposeAsync();");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();

            // Reuses one connection and transaction for the entire batch.
            sb.AppendLine(
                $"    public async Task UpdateRangeAsync(IEnumerable<{entity.FullName}> entities, CancellationToken ct = default)"
            );
            sb.AppendLine("    {");
            sb.AppendLine("        var (conn, tx, shouldDispose) = await GetConnectionAsync(ct);");
            sb.AppendLine("        DbTransaction? localTx = null;");
            sb.AppendLine(
                "        if (tx == null) localTx = await conn.BeginTransactionAsync(ct);"
            );
            sb.AppendLine("        var activeTx = tx ?? localTx;");
            sb.AppendLine("        try");
            sb.AppendLine("        {");
            sb.AppendLine("            foreach (var item in entities)");
            sb.AppendLine("            {");
            sb.AppendLine("                await using var cmd = conn.CreateCommand();");
            sb.AppendLine("                cmd.Transaction = activeTx;");
            sb.AppendLine("                cmd.CommandText = _updateSql;");
            foreach (var col in updateCols)
            {
                sb.AppendLine("                {");
                sb.AppendLine("                    var p = cmd.CreateParameter();");
                sb.AppendLine(
                    $"                    p.ParameterName = ParamName(\"{col.ColumnName}\");"
                );
                if (col.IsJson)
                {
                    if (!string.IsNullOrEmpty(col.JsonContextTypeFullName))
                    {
                        sb.AppendLine(
                            $"                    p.Value = item.{col.PropertyName} != null ? JsonSerializer.Serialize(item.{col.PropertyName}, typeof({col.TypeFullName}), {col.JsonContextTypeFullName}.Default) : DBNull.Value;"
                        );
                    }
                    else
                    {
                        sb.AppendLine(
                            $"                    var jsonCtx = LinKitDataJsonSerializerAccessor.Context;"
                        );
                        sb.AppendLine(
                            $"                    p.Value = item.{col.PropertyName} != null ? (jsonCtx != null ? JsonSerializer.Serialize(item.{col.PropertyName}, typeof({col.TypeFullName}), jsonCtx) : JsonSerializer.Serialize(item.{col.PropertyName})) : DBNull.Value;"
                        );
                    }
                }
                else if (col.IsEnum)
                {
                    sb.AppendLine($"                    p.Value = (int)item.{col.PropertyName};");
                }
                else
                {
                    sb.AppendLine(
                        $"                    p.Value = DbValue(item.{col.PropertyName});"
                    );
                }
                sb.AppendLine("                    cmd.Parameters.Add(p);");
                sb.AppendLine("                }");
            }
            sb.AppendLine("                {");
            sb.AppendLine("                    var p = cmd.CreateParameter();");
            sb.AppendLine("                    p.ParameterName = ParamName(\"id\");");
            sb.AppendLine($"                    p.Value = DbValue(item.{pkPropName});");
            sb.AppendLine("                    cmd.Parameters.Add(p);");
            sb.AppendLine("                }");
            sb.AppendLine("                await cmd.ExecuteNonQueryAsync(ct);");
            sb.AppendLine("            }");
            sb.AppendLine("            if (localTx != null) await localTx.CommitAsync(ct);");
            sb.AppendLine("        }");
            sb.AppendLine("        catch");
            sb.AppendLine("        {");
            sb.AppendLine("            if (localTx != null) await localTx.RollbackAsync(ct);");
            sb.AppendLine("            throw;");
            sb.AppendLine("        }");
            sb.AppendLine("        finally");
            sb.AppendLine("        {");
            sb.AppendLine("            if (localTx != null) await localTx.DisposeAsync();");
            sb.AppendLine("            if (shouldDispose) await conn.DisposeAsync();");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine(
                $"    public async Task DeleteAsync({pkType} id, CancellationToken ct = default)"
            );
            sb.AppendLine("    {");
            sb.AppendLine("        var (conn, tx, shouldDispose) = await GetConnectionAsync(ct);");
            sb.AppendLine("        try");
            sb.AppendLine("        {");
            sb.AppendLine("            await using var cmd = conn.CreateCommand();");
            sb.AppendLine("            cmd.Transaction = tx;");
            sb.AppendLine("            cmd.CommandText = _deleteSql;");
            sb.AppendLine("            var p = cmd.CreateParameter();");
            sb.AppendLine("            p.ParameterName = ParamName(\"id\");");
            sb.AppendLine("            p.Value = DbValue(id);");
            sb.AppendLine("            cmd.Parameters.Add(p);");
            sb.AppendLine();
            sb.AppendLine("            await cmd.ExecuteNonQueryAsync(ct);");
            sb.AppendLine("        }");
            sb.AppendLine("        finally");
            sb.AppendLine("        {");
            sb.AppendLine("            if (shouldDispose) await conn.DisposeAsync();");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();

            // Splits large deletes into chunks to stay within database parameter limits.
            sb.AppendLine(
                $"    public async Task DeleteRangeAsync(IEnumerable<{pkType}> ids, CancellationToken ct = default)"
            );
            sb.AppendLine("    {");
            sb.AppendLine($"        var batch = new List<{pkType}>();");
            sb.AppendLine("        foreach (var id in ids)");
            sb.AppendLine("        {");
            sb.AppendLine("            batch.Add(id);");
            sb.AppendLine(
                "            if (batch.Count >= 500) { await DeleteBatchAsync(batch, ct); batch.Clear(); }"
            );
            sb.AppendLine("        }");
            sb.AppendLine("        if (batch.Count > 0) await DeleteBatchAsync(batch, ct);");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine(
                $"    private async Task DeleteBatchAsync(List<{pkType}> batch, CancellationToken ct)"
            );
            sb.AppendLine("    {");
            sb.AppendLine("        if (batch.Count == 0) return;");
            sb.AppendLine("        var (conn, tx, shouldDispose) = await GetConnectionAsync(ct);");
            sb.AppendLine("        try");
            sb.AppendLine("        {");
            sb.AppendLine("            await using var cmd = conn.CreateCommand();");
            sb.AppendLine("            cmd.Transaction = tx;");
            sb.AppendLine("            var sqlSb = new System.Text.StringBuilder();");
            sb.AppendLine("            string tablePrefix = _dialect switch");
            sb.AppendLine("            {");
            if (hasSoftDelete)
            {
                sb.AppendLine(
                    $"                DatabaseDialect.SqlServer => \"UPDATE {tableSqlServer} SET [{softCol}] = SYSUTCDATETIME() WHERE [{pkColName}] IN (\","
                );
                sb.AppendLine(
                    $"                DatabaseDialect.MySql => \"UPDATE {tableMySql} SET `{softCol}` = CURRENT_TIMESTAMP WHERE `{pkColName}` IN (\","
                );
                sb.AppendLine(
                    $"                _ => \"UPDATE {tableAnsi} SET \\\"{softCol}\\\" = CURRENT_TIMESTAMP WHERE \\\"{pkColName}\\\" IN (\""
                );
            }
            else
            {
                sb.AppendLine(
                    $"                DatabaseDialect.SqlServer => \"DELETE FROM {tableSqlServer} WHERE [{pkColName}] IN (\","
                );
                sb.AppendLine(
                    $"                DatabaseDialect.MySql => \"DELETE FROM {tableMySql} WHERE `{pkColName}` IN (\","
                );
                sb.AppendLine(
                    $"                _ => \"DELETE FROM {tableAnsi} WHERE \\\"{pkColName}\\\" IN (\""
                );
            }
            sb.AppendLine("            };");
            sb.AppendLine("            sqlSb.Append(tablePrefix);");
            sb.AppendLine("            for (int i = 0; i < batch.Count; i++)");
            sb.AppendLine("            {");
            sb.AppendLine("                if (i > 0) sqlSb.Append(',');");
            sb.AppendLine($"                sqlSb.Append(ParamName(\"id\" + i));");
            sb.AppendLine("                var p = cmd.CreateParameter();");
            sb.AppendLine($"                p.ParameterName = ParamName(\"id\" + i);");
            sb.AppendLine("                p.Value = DbValue(batch[i]);");
            sb.AppendLine("                cmd.Parameters.Add(p);");
            sb.AppendLine("            }");
            sb.AppendLine("            sqlSb.Append(\");\");");
            sb.AppendLine("            cmd.CommandText = sqlSb.ToString();");
            sb.AppendLine("            await cmd.ExecuteNonQueryAsync(ct);");
            sb.AppendLine("        }");
            sb.AppendLine("        finally");
            sb.AppendLine("        {");
            sb.AppendLine("            if (shouldDispose) await conn.DisposeAsync();");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine("    public async Task<long> CountAsync(CancellationToken ct = default)");
            sb.AppendLine("    {");
            sb.AppendLine("        var (conn, tx, shouldDispose) = await GetConnectionAsync(ct);");
            sb.AppendLine("        try");
            sb.AppendLine("        {");
            sb.AppendLine("            await using var cmd = conn.CreateCommand();");
            sb.AppendLine("            cmd.Transaction = tx;");
            sb.AppendLine("            cmd.CommandText = _countSql;");
            sb.AppendLine("            var res = await cmd.ExecuteScalarAsync(ct);");
            sb.AppendLine("            return Convert.ToInt64(res);");
            sb.AppendLine("        }");
            sb.AppendLine("        finally");
            sb.AppendLine("        {");
            sb.AppendLine("            if (shouldDispose) await conn.DisposeAsync();");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine(
                $"    public async Task<bool> ExistsAsync({pkType} id, CancellationToken ct = default)"
            );
            sb.AppendLine("    {");
            sb.AppendLine("        var (conn, tx, shouldDispose) = await GetConnectionAsync(ct);");
            sb.AppendLine("        try");
            sb.AppendLine("        {");
            sb.AppendLine("            await using var cmd = conn.CreateCommand();");
            sb.AppendLine("            cmd.Transaction = tx;");
            sb.AppendLine("            cmd.CommandText = _existsSql;");
            sb.AppendLine("            var p = cmd.CreateParameter();");
            sb.AppendLine("            p.ParameterName = ParamName(\"id\");");
            sb.AppendLine("            p.Value = DbValue(id);");
            sb.AppendLine("            cmd.Parameters.Add(p);");
            sb.AppendLine();
            sb.AppendLine("            var res = await cmd.ExecuteScalarAsync(ct);");
            sb.AppendLine("            return res != null && res != DBNull.Value;");
            sb.AppendLine("        }");
            sb.AppendLine("        finally");
            sb.AppendLine("        {");
            sb.AppendLine("            if (shouldDispose) await conn.DisposeAsync();");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine(
                $"    public async Task<List<{entity.FullName}>> QuerySqlAsync(string sql, object? parameters = null, CancellationToken ct = default)"
            );
            sb.AppendLine("    {");
            sb.AppendLine("        var (conn, tx, shouldDispose) = await GetConnectionAsync(ct);");
            sb.AppendLine("        try");
            sb.AppendLine("        {");
            sb.AppendLine("            await using var cmd = conn.CreateCommand();");
            sb.AppendLine("            cmd.Transaction = tx;");
            sb.AppendLine("            cmd.CommandText = sql;");
            sb.AppendLine("            AttachParameters(cmd, parameters);");
            sb.AppendLine();
            sb.AppendLine($"            var list = new List<{entity.FullName}>();");
            sb.AppendLine("            await using var reader = await cmd.ExecuteReaderAsync(ct);");
            sb.AppendLine($"            var ords = reader.{entity.Name}Ordinals();");
            sb.AppendLine("            while (await reader.ReadAsync(ct))");
            sb.AppendLine("            {");
            sb.AppendLine($"                list.Add(reader.Read{entity.Name}(ords));");
            sb.AppendLine("            }");
            sb.AppendLine("            return list;");
            sb.AppendLine("        }");
            sb.AppendLine("        finally");
            sb.AppendLine("        {");
            sb.AppendLine("            if (shouldDispose) await conn.DisposeAsync();");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine(
                $"    public async Task<{entity.FullName}?> QuerySingleSqlAsync(string sql, object? parameters = null, CancellationToken ct = default)"
            );
            sb.AppendLine("    {");
            sb.AppendLine("        var (conn, tx, shouldDispose) = await GetConnectionAsync(ct);");
            sb.AppendLine("        try");
            sb.AppendLine("        {");
            sb.AppendLine("            await using var cmd = conn.CreateCommand();");
            sb.AppendLine("            cmd.Transaction = tx;");
            sb.AppendLine("            cmd.CommandText = sql;");
            sb.AppendLine("            AttachParameters(cmd, parameters);");
            sb.AppendLine();
            sb.AppendLine("            await using var reader = await cmd.ExecuteReaderAsync(ct);");
            sb.AppendLine(
                $"            return await reader.ReadAsync(ct) ? reader.Read{entity.Name}() : null;"
            );
            sb.AppendLine("        }");
            sb.AppendLine("        finally");
            sb.AppendLine("        {");
            sb.AppendLine("            if (shouldDispose) await conn.DisposeAsync();");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine(
                "    public async Task<int> ExecuteSqlAsync(string sql, object? parameters = null, CancellationToken ct = default)"
            );
            sb.AppendLine("    {");
            sb.AppendLine("        var (conn, tx, shouldDispose) = await GetConnectionAsync(ct);");
            sb.AppendLine("        try");
            sb.AppendLine("        {");
            sb.AppendLine("            await using var cmd = conn.CreateCommand();");
            sb.AppendLine("            cmd.Transaction = tx;");
            sb.AppendLine("            cmd.CommandText = sql;");
            sb.AppendLine("            AttachParameters(cmd, parameters);");
            sb.AppendLine("            return await cmd.ExecuteNonQueryAsync(ct);");
            sb.AppendLine("        }");
            sb.AppendLine("        finally");
            sb.AppendLine("        {");
            sb.AppendLine("            if (shouldDispose) await conn.DisposeAsync();");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine(
                "    public async Task<TScalar?> ExecuteScalarSqlAsync<TScalar>(string sql, object? parameters = null, CancellationToken ct = default)"
            );
            sb.AppendLine("    {");
            sb.AppendLine("        var (conn, tx, shouldDispose) = await GetConnectionAsync(ct);");
            sb.AppendLine("        try");
            sb.AppendLine("        {");
            sb.AppendLine("            await using var cmd = conn.CreateCommand();");
            sb.AppendLine("            cmd.Transaction = tx;");
            sb.AppendLine("            cmd.CommandText = sql;");
            sb.AppendLine("            AttachParameters(cmd, parameters);");
            sb.AppendLine("            var res = await cmd.ExecuteScalarAsync(ct);");
            sb.AppendLine("            if (res == null || res == DBNull.Value) return default;");
            sb.AppendLine("            if (res is TScalar scalar) return scalar;");
            sb.AppendLine("            return (TScalar)Convert.ChangeType(res, typeof(TScalar));");
            sb.AppendLine("        }");
            sb.AppendLine("        finally");
            sb.AppendLine("        {");
            sb.AppendLine("            if (shouldDispose) await conn.DisposeAsync();");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine(
                $"    public IFluentQuery<{entity.FullName}> Query() => new {entity.Name}FluentQuery(this);"
            );
            sb.AppendLine();
            sb.AppendLine(
                $"    public ILinKitQueryable<{entity.FullName}> AsQueryable() => new LinKitQueryable<{entity.FullName}>(new LinKitQueryProvider<{entity.FullName}>(() => Query(), _dialect, _propertyToColumn));"
            );
            sb.AppendLine(
                $"    public ILinKitQueryable<{entity.FullName}> Table => AsQueryable();"
            );
            sb.AppendLine();

            // Custom methods from interface if any
            if (customInterface != null)
            {
                foreach (var method in customInterface.QueryMethods)
                {
                    if (method.CustomSql is null)
                        continue;

                    if (
                        method.MethodName
                        is "GetByIdAsync"
                            or "ListAsync"
                            or "GetPagedAsync"
                            or "InsertAsync"
                            or "InsertRangeAsync"
                            or "UpdateAsync"
                            or "UpdateRangeAsync"
                            or "DeleteAsync"
                            or "DeleteRangeAsync"
                            or "CountAsync"
                            or "ExistsAsync"
                            or "QuerySqlAsync"
                            or "QuerySingleSqlAsync"
                            or "ExecuteSqlAsync"
                            or "ExecuteScalarSqlAsync"
                            or "Query"
                            or "Table"
                            or "AsQueryable"
                    )
                        continue;

                    var paramList = string.Join(
                        ", ",
                        method.Parameters.Select(p => $"{p.TypeFullName} {p.Name}")
                    );
                    var cancellationToken =
                        method
                            .Parameters.FirstOrDefault(p =>
                                p.TypeFullName == "global::System.Threading.CancellationToken"
                            )
                            ?.Name
                        ?? "global::System.Threading.CancellationToken.None";
                    sb.AppendLine();
                    sb.AppendLine(
                        $"    public async {method.ReturnTypeFullName} {method.MethodName}({paramList})"
                    );
                    sb.AppendLine("    {");
                    sb.AppendLine(
                        $"        var (conn, tx, shouldDispose) = await GetConnectionAsync({cancellationToken});"
                    );
                    sb.AppendLine("        try");
                    sb.AppendLine("        {");
                    sb.AppendLine("            await using var cmd = conn.CreateCommand();");
                    sb.AppendLine("            cmd.Transaction = tx;");
                    string sqlToRun =
                        method.CustomSql ?? $"SELECT {allColsAnsi} FROM {tableAnsi}";
                    sb.AppendLine($"            cmd.CommandText = @\"{sqlToRun.Replace("\"", "\"\"")}\";");

                    foreach (var p in method.Parameters)
                    {
                        if (p.TypeFullName == "global::System.Threading.CancellationToken")
                            continue;
                        sb.AppendLine("            {");
                        sb.AppendLine("                var p = cmd.CreateParameter();");
                        sb.AppendLine(
                            $"                p.ParameterName = ParamName(\"{p.Name}\");"
                        );
                        sb.AppendLine($"                p.Value = DbValue({p.Name});");
                        sb.AppendLine("                cmd.Parameters.Add(p);");
                        sb.AppendLine("            }");
                    }

                    if (method.ReturnsList)
                    {
                        sb.AppendLine($"            var list = new List<{entity.FullName}>();");
                        sb.AppendLine(
                            $"            await using var reader = await cmd.ExecuteReaderAsync({cancellationToken});"
                        );
                        sb.AppendLine($"            var ords = reader.{entity.Name}Ordinals();");
                        sb.AppendLine(
                            $"            while (await reader.ReadAsync({cancellationToken}))"
                        );
                        sb.AppendLine("            {");
                        sb.AppendLine($"                list.Add(reader.Read{entity.Name}(ords));");
                        sb.AppendLine("            }");
                        sb.AppendLine("            return list;");
                    }
                    else
                    {
                        sb.AppendLine(
                            $"            await using var reader = await cmd.ExecuteReaderAsync({cancellationToken});"
                        );
                        sb.AppendLine(
                            $"            return await reader.ReadAsync({cancellationToken}) ? reader.Read{entity.Name}() : null;"
                        );
                    }

                    sb.AppendLine("        }");
                    sb.AppendLine("        finally");
                    sb.AppendLine("        {");
                    sb.AppendLine("            if (shouldDispose) await conn.DisposeAsync();");
                    sb.AppendLine("        }");
                    sb.AppendLine("    }");
                }
            }

            sb.AppendLine(
                $"        public class {entity.Name}FluentQuery : IFluentQuery<{entity.FullName}>"
            );
            sb.AppendLine("    {");
            sb.AppendLine($"        private readonly {entity.Name}Repository _repo;");
            sb.AppendLine(
                "        private readonly List<string> _whereConditions = new List<string>();"
            );
            sb.AppendLine(
                "        private readonly List<object?> _parameters = new List<object?>();"
            );
            sb.AppendLine("        private int _expressionParameterIndex;");
            sb.AppendLine("        private string? _orderBy;");
            sb.AppendLine("        private int _skip = 0;");
            sb.AppendLine("        private int _take = int.MaxValue;");
            sb.AppendLine("        private bool _takeSet;");
            sb.AppendLine();
            sb.AppendLine($"        public {entity.Name}FluentQuery({entity.Name}Repository repo)");
            sb.AppendLine("        {");
            sb.AppendLine("            _repo = repo;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine(
                $"        public IFluentQuery<{entity.FullName}> Where(string sqlCondition, object? parameters = null)"
            );
            sb.AppendLine("        {");
            sb.AppendLine("            if (!string.IsNullOrWhiteSpace(sqlCondition))");
            sb.AppendLine("            {");
            sb.AppendLine("                _whereConditions.Add(sqlCondition);");
            sb.AppendLine("                if (parameters != null) _parameters.Add(parameters);");
            sb.AppendLine("            }");
            sb.AppendLine("            return this;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine(
                $"        public IFluentQuery<{entity.FullName}> Where(Expression<Func<{entity.FullName}, bool>> predicate)"
            );
            sb.AppendLine("        {");
            sb.AppendLine("            ArgumentNullException.ThrowIfNull(predicate);");
            sb.AppendLine("            var translated = new ExpressionSqlTranslator(");
            sb.AppendLine("                _repo._dialect,");
            sb.AppendLine("                _propertyToColumn,");
            sb.AppendLine(
                "                _expressionParameterIndex).TranslatePredicate(predicate);"
            );
            sb.AppendLine("            if (!string.IsNullOrWhiteSpace(translated.WhereSql))");
            sb.AppendLine("            {");
            sb.AppendLine("                _whereConditions.Add(translated.WhereSql);");
            sb.AppendLine("                _parameters.Add(translated.Parameters);");
            sb.AppendLine(
                "                _expressionParameterIndex += translated.Parameters.Count;"
            );
            sb.AppendLine("            }");
            sb.AppendLine("            return this;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        private string QuoteCol(string col)");
            sb.AppendLine("        {");
            sb.AppendLine("            return _repo._dialect switch");
            sb.AppendLine("            {");
            sb.AppendLine(
                "                DatabaseDialect.SqlServer => \"[\" + col.Replace(\"]\", \"]]\") + \"]\","
            );
            sb.AppendLine(
                "                DatabaseDialect.MySql => \"`\" + col.Replace(\"`\", \"``\") + \"`\","
            );
            sb.AppendLine(
                "                _ => \"\\\"\" + col.Replace(\"\\\"\", \"\\\"\\\"\") + \"\\\"\""
            );
            sb.AppendLine("            };");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine($"        public IFluentQuery<{entity.FullName}> OrderBy(string column)");
            sb.AppendLine("        {");
            sb.AppendLine("            _orderBy = $\"{QuoteCol(column)} ASC\";");
            sb.AppendLine("            return this;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine(
                $"        public IFluentQuery<{entity.FullName}> OrderBy<TKey>(Expression<Func<{entity.FullName}, TKey>> keySelector)"
            );
            sb.AppendLine("        {");
            sb.AppendLine(
                "            _orderBy = new ExpressionSqlTranslator(_repo._dialect, _propertyToColumn).TranslateOrderBy(keySelector);"
            );
            sb.AppendLine("            return this;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine(
                $"        public IFluentQuery<{entity.FullName}> OrderByDescending(string column)"
            );
            sb.AppendLine("        {");
            sb.AppendLine("            _orderBy = $\"{QuoteCol(column)} DESC\";");
            sb.AppendLine("            return this;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine(
                $"        public IFluentQuery<{entity.FullName}> OrderByDescending<TKey>(Expression<Func<{entity.FullName}, TKey>> keySelector)"
            );
            sb.AppendLine("        {");
            sb.AppendLine(
                "            _orderBy = new ExpressionSqlTranslator(_repo._dialect, _propertyToColumn).TranslateOrderBy(keySelector, descending: true);"
            );
            sb.AppendLine("            return this;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine(
                $"        public IFluentQuery<{entity.FullName}> ThenBy<TKey>(Expression<Func<{entity.FullName}, TKey>> keySelector)"
            );
            sb.AppendLine("        {");
            sb.AppendLine(
                "            if (_orderBy is null) throw new InvalidOperationException(\"ThenBy requires an OrderBy expression first.\");"
            );
            sb.AppendLine(
                "            _orderBy += \", \" + new ExpressionSqlTranslator(_repo._dialect, _propertyToColumn).TranslateOrderBy(keySelector);"
            );
            sb.AppendLine("            return this;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine(
                $"        public IFluentQuery<{entity.FullName}> ThenByDescending<TKey>(Expression<Func<{entity.FullName}, TKey>> keySelector)"
            );
            sb.AppendLine("        {");
            sb.AppendLine(
                "            if (_orderBy is null) throw new InvalidOperationException(\"ThenByDescending requires an OrderBy expression first.\");"
            );
            sb.AppendLine(
                "            _orderBy += \", \" + new ExpressionSqlTranslator(_repo._dialect, _propertyToColumn).TranslateOrderBy(keySelector, descending: true);"
            );
            sb.AppendLine("            return this;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine($"        public IFluentQuery<{entity.FullName}> ThenBy(string column)");
            sb.AppendLine("        {");
            sb.AppendLine(
                "            if (_orderBy is null) throw new InvalidOperationException(\"ThenBy requires an OrderBy expression first.\");"
            );
            sb.AppendLine("            _orderBy += \", \" + QuoteCol(column) + \" ASC\";");
            sb.AppendLine("            return this;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine(
                $"        public IFluentQuery<{entity.FullName}> ThenByDescending(string column)"
            );
            sb.AppendLine("        {");
            sb.AppendLine(
                "            if (_orderBy is null) throw new InvalidOperationException(\"ThenByDescending requires an OrderBy expression first.\");"
            );
            sb.AppendLine("            _orderBy += \", \" + QuoteCol(column) + \" DESC\";");
            sb.AppendLine("            return this;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine($"        public IFluentQuery<{entity.FullName}> Skip(int count)");
            sb.AppendLine("        {");
            sb.AppendLine("            count = Math.Max(0, count);");
            sb.AppendLine("            _skip += count;");
            sb.AppendLine("            if (_takeSet) _take = Math.Max(0, _take - count);");
            sb.AppendLine("            return this;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine($"        public IFluentQuery<{entity.FullName}> Take(int count)");
            sb.AppendLine("        {");
            sb.AppendLine("            count = Math.Max(0, count);");
            sb.AppendLine("            _take = _takeSet ? Math.Min(_take, count) : count;");
            sb.AppendLine("            _takeSet = true;");
            sb.AppendLine("            return this;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        private string BuildWhereClause()");
            sb.AppendLine("        {");
            sb.AppendLine("            var conditions = new List<string>(_whereConditions);");
            if (hasSoftDelete)
            {
                sb.AppendLine("            var softDeleteCondition = _repo._dialect switch");
                sb.AppendLine("            {");
                sb.AppendLine(
                    $"                DatabaseDialect.SqlServer => \"[{softCol}] IS NULL\","
                );
                sb.AppendLine($"                DatabaseDialect.MySql => \"`{softCol}` IS NULL\",");
                sb.AppendLine($"                _ => \"\\\"{softCol}\\\" IS NULL\"");
                sb.AppendLine("            };");
                sb.AppendLine("            conditions.Insert(0, softDeleteCondition);");
            }
            sb.AppendLine("            if (conditions.Count == 0) return \"\";");
            sb.AppendLine(
                "            return \" WHERE \" + string.Join(\" AND \", conditions.Select(c => $\"({c})\"));"
            );
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine(
                $"        public async Task<List<{entity.FullName}>> ToListAsync(CancellationToken ct = default)"
            );
            sb.AppendLine("        {");
            sb.AppendLine("            ct.ThrowIfCancellationRequested();");
            sb.AppendLine($"            if (_take == 0) return new List<{entity.FullName}>();");
            sb.AppendLine(
                $"            var order = _orderBy ?? $\"{{QuoteCol(\"{pkColName}\")}} ASC\";"
            );
            sb.AppendLine("            bool hasPaging = _takeSet || _skip > 0;");
            sb.AppendLine("            string sql = _repo._dialect switch");
            sb.AppendLine("            {");
            sb.AppendLine(
                $"                DatabaseDialect.SqlServer => hasPaging ? $\"SELECT {allColsSql} FROM {tableSqlServer}{{BuildWhereClause()}} ORDER BY {{order}} OFFSET {{_skip}} ROWS FETCH NEXT {{_take}} ROWS ONLY;\" : $\"SELECT {allColsSql} FROM {tableSqlServer}{{BuildWhereClause()}} ORDER BY {{order}};\","
            );
            sb.AppendLine(
                $"                DatabaseDialect.MySql => hasPaging ? $\"SELECT {allColsMySql} FROM {tableMySql}{{BuildWhereClause()}} ORDER BY {{order}} LIMIT {{_take}} OFFSET {{_skip}};\" : $\"SELECT {allColsMySql} FROM {tableMySql}{{BuildWhereClause()}} ORDER BY {{order}};\","
            );
            sb.AppendLine(
                $"                DatabaseDialect.Oracle => hasPaging ? $\"SELECT {allColsAnsi} FROM {tableAnsi}{{BuildWhereClause()}} ORDER BY {{order}} OFFSET {{_skip}} ROWS FETCH NEXT {{_take}} ROWS ONLY;\" : $\"SELECT {allColsAnsi} FROM {tableAnsi}{{BuildWhereClause()}} ORDER BY {{order}};\","
            );
            sb.AppendLine(
                $"                _ => hasPaging ? $\"SELECT {allColsAnsi} FROM {tableAnsi}{{BuildWhereClause()}} ORDER BY {{order}} LIMIT {{_take}} OFFSET {{_skip}};\" : $\"SELECT {allColsAnsi} FROM {tableAnsi}{{BuildWhereClause()}} ORDER BY {{order}};\""
            );
            sb.AppendLine("            };");
            sb.AppendLine(
                "            var (conn, tx, shouldDispose) = await _repo.GetConnectionAsync(ct);"
            );
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine("                await using var cmd = conn.CreateCommand();");
            sb.AppendLine("                cmd.Transaction = tx;");
            sb.AppendLine("                cmd.CommandText = sql;");
            sb.AppendLine(
                "                foreach (var p in _parameters) _repo.AttachParameters(cmd, p);"
            );
            sb.AppendLine($"                var list = new List<{entity.FullName}>();");
            sb.AppendLine(
                "                await using var reader = await cmd.ExecuteReaderAsync(ct);"
            );
            sb.AppendLine($"                var ords = reader.{entity.Name}Ordinals();");
            sb.AppendLine(
                "                while (await reader.ReadAsync(ct)) list.Add(reader.Read"
                    + entity.Name
                    + "(ords));"
            );
            sb.AppendLine("                return list;");
            sb.AppendLine("            }");
            sb.AppendLine("            finally");
            sb.AppendLine("            {");
            sb.AppendLine("                if (shouldDispose) await conn.DisposeAsync();");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine(
                $"        public async Task<{entity.FullName}?> FirstOrDefaultAsync(CancellationToken ct = default)"
            );
            sb.AppendLine("        {");
            sb.AppendLine("            ct.ThrowIfCancellationRequested();");
            sb.AppendLine("            if (_take == 0) return null;");
            sb.AppendLine(
                $"            var order = _orderBy ?? $\"{{QuoteCol(\"{pkColName}\")}} ASC\";"
            );
            sb.AppendLine("            string sql = _repo._dialect switch");
            sb.AppendLine("            {");
            sb.AppendLine(
                $"                DatabaseDialect.SqlServer => _skip > 0 ? $\"SELECT {allColsSql} FROM {tableSqlServer}{{BuildWhereClause()}} ORDER BY {{order}} OFFSET {{_skip}} ROWS FETCH NEXT 1 ROWS ONLY;\" : $\"SELECT TOP 1 {allColsSql} FROM {tableSqlServer}{{BuildWhereClause()}} ORDER BY {{order}};\","
            );
            sb.AppendLine(
                $"                DatabaseDialect.MySql => _skip > 0 ? $\"SELECT {allColsMySql} FROM {tableMySql}{{BuildWhereClause()}} ORDER BY {{order}} LIMIT 1 OFFSET {{_skip}};\" : $\"SELECT {allColsMySql} FROM {tableMySql}{{BuildWhereClause()}} ORDER BY {{order}} LIMIT 1;\","
            );
            sb.AppendLine(
                $"                DatabaseDialect.Oracle => _skip > 0 ? $\"SELECT {allColsAnsi} FROM {tableAnsi}{{BuildWhereClause()}} ORDER BY {{order}} OFFSET {{_skip}} ROWS FETCH NEXT 1 ROWS ONLY;\" : $\"SELECT {allColsAnsi} FROM {tableAnsi}{{BuildWhereClause()}} ORDER BY {{order}} FETCH FIRST 1 ROWS ONLY;\","
            );
            sb.AppendLine(
                $"                _ => _skip > 0 ? $\"SELECT {allColsAnsi} FROM {tableAnsi}{{BuildWhereClause()}} ORDER BY {{order}} LIMIT 1 OFFSET {{_skip}};\" : $\"SELECT {allColsAnsi} FROM {tableAnsi}{{BuildWhereClause()}} ORDER BY {{order}} LIMIT 1;\""
            );
            sb.AppendLine("            };");
            sb.AppendLine(
                "            var (conn, tx, shouldDispose) = await _repo.GetConnectionAsync(ct);"
            );
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine("                await using var cmd = conn.CreateCommand();");
            sb.AppendLine("                cmd.Transaction = tx;");
            sb.AppendLine("                cmd.CommandText = sql;");
            sb.AppendLine(
                "                foreach (var p in _parameters) _repo.AttachParameters(cmd, p);"
            );
            sb.AppendLine(
                "                await using var reader = await cmd.ExecuteReaderAsync(ct);"
            );
            sb.AppendLine(
                $"                return await reader.ReadAsync(ct) ? reader.Read{entity.Name}() : null;"
            );
            sb.AppendLine("            }");
            sb.AppendLine("            finally");
            sb.AppendLine("            {");
            sb.AppendLine("                if (shouldDispose) await conn.DisposeAsync();");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine(
                "        public async Task<long> CountAsync(CancellationToken ct = default)"
            );
            sb.AppendLine("        {");
            sb.AppendLine("            ct.ThrowIfCancellationRequested();");
            sb.AppendLine("            string sql = _repo._dialect switch");
            sb.AppendLine("            {");
            sb.AppendLine(
                $"                DatabaseDialect.SqlServer => $\"SELECT COUNT(*) FROM {tableSqlServer}{{BuildWhereClause()}};\","
            );
            sb.AppendLine(
                $"                DatabaseDialect.MySql => $\"SELECT COUNT(*) FROM {tableMySql}{{BuildWhereClause()}};\","
            );
            sb.AppendLine(
                $"                _ => $\"SELECT COUNT(*) FROM {tableAnsi}{{BuildWhereClause()}};\""
            );
            sb.AppendLine("            };");
            sb.AppendLine(
                "            var (conn, tx, shouldDispose) = await _repo.GetConnectionAsync(ct);"
            );
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine("                await using var cmd = conn.CreateCommand();");
            sb.AppendLine("                cmd.Transaction = tx;");
            sb.AppendLine("                cmd.CommandText = sql;");
            sb.AppendLine(
                "                foreach (var p in _parameters) _repo.AttachParameters(cmd, p);"
            );
            sb.AppendLine("                var res = await cmd.ExecuteScalarAsync(ct);");
            sb.AppendLine("                return Convert.ToInt64(res);");
            sb.AppendLine("            }");
            sb.AppendLine("            finally");
            sb.AppendLine("            {");
            sb.AppendLine("                if (shouldDispose) await conn.DisposeAsync();");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine(
                "        public async Task<bool> AnyAsync(CancellationToken ct = default)"
            );
            sb.AppendLine("        {");
            sb.AppendLine("            ct.ThrowIfCancellationRequested();");
            sb.AppendLine("            if (_take == 0) return false;");
            sb.AppendLine(
                $"            var order = _orderBy ?? $\"{{QuoteCol(\"{pkColName}\")}} ASC\";"
            );
            sb.AppendLine("            string sql = _repo._dialect switch");
            sb.AppendLine("            {");
            sb.AppendLine(
                $"                DatabaseDialect.SqlServer => _skip > 0 ? $\"SELECT 1 FROM {tableSqlServer}{{BuildWhereClause()}} ORDER BY {{order}} OFFSET {{_skip}} ROWS FETCH NEXT 1 ROWS ONLY;\" : $\"SELECT TOP 1 1 FROM {tableSqlServer}{{BuildWhereClause()}};\","
            );
            sb.AppendLine(
                $"                DatabaseDialect.MySql => _skip > 0 ? $\"SELECT 1 FROM {tableMySql}{{BuildWhereClause()}} ORDER BY {{order}} LIMIT 1 OFFSET {{_skip}};\" : $\"SELECT 1 FROM {tableMySql}{{BuildWhereClause()}} LIMIT 1;\","
            );
            sb.AppendLine(
                $"                DatabaseDialect.Oracle => _skip > 0 ? $\"SELECT 1 FROM {tableAnsi}{{BuildWhereClause()}} ORDER BY {{order}} OFFSET {{_skip}} ROWS FETCH NEXT 1 ROWS ONLY;\" : $\"SELECT 1 FROM {tableAnsi}{{BuildWhereClause()}} FETCH FIRST 1 ROWS ONLY;\","
            );
            sb.AppendLine(
                $"                _ => _skip > 0 ? $\"SELECT 1 FROM {tableAnsi}{{BuildWhereClause()}} ORDER BY {{order}} LIMIT 1 OFFSET {{_skip}};\" : $\"SELECT 1 FROM {tableAnsi}{{BuildWhereClause()}} LIMIT 1;\""
            );
            sb.AppendLine("            };");
            sb.AppendLine(
                "            var (conn, tx, shouldDispose) = await _repo.GetConnectionAsync(ct);"
            );
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine("                await using var cmd = conn.CreateCommand();");
            sb.AppendLine("                cmd.Transaction = tx;");
            sb.AppendLine("                cmd.CommandText = sql;");
            sb.AppendLine(
                "                foreach (var p in _parameters) _repo.AttachParameters(cmd, p);"
            );
            sb.AppendLine("                var res = await cmd.ExecuteScalarAsync(ct);");
            sb.AppendLine("                return res != null && res != DBNull.Value;");
            sb.AppendLine("            }");
            sb.AppendLine("            finally");
            sb.AppendLine("            {");
            sb.AppendLine("                if (shouldDispose) await conn.DisposeAsync();");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine(
                $"        public async Task<PagedResult<{entity.FullName}>> ToPagedListAsync(int pageNumber, int pageSize, CancellationToken ct = default)"
            );
            sb.AppendLine("        {");
            sb.AppendLine("            if (pageNumber < 1) pageNumber = 1;");
            sb.AppendLine("            if (pageSize < 1) pageSize = 10;");
            sb.AppendLine("            _skip = checked((pageNumber - 1) * pageSize);");
            sb.AppendLine("            _take = pageSize;");
            sb.AppendLine("            _takeSet = true;");
            sb.AppendLine("            long total = await CountAsync(ct);");
            sb.AppendLine("            var items = await ToListAsync(ct);");
            sb.AppendLine($"            return new PagedResult<{entity.FullName}>");
            sb.AppendLine("            {");
            sb.AppendLine("                Items = items,");
            sb.AppendLine("                TotalCount = total,");
            sb.AppendLine("                PageNumber = pageNumber,");
            sb.AppendLine("                PageSize = pageSize");
            sb.AppendLine("            };");
            sb.AppendLine("        }");
            sb.AppendLine("    }");

            sb.AppendLine("}");

            // Safe default IRepository: delegate standard CRUD to the typed repository, which enforces tenant,
            // soft-delete and optimistic concurrency. Query/raw-SQL escape hatches are rejected on the default
            // interface so a consumer cannot silently bypass those guards; use the typed repository for them.
            var safeRepoName = $"{entity.Name}SafeRepository";
            var typedRepoFullName = string.IsNullOrWhiteSpace(entity.Namespace)
                ? $"global::{entity.Name}TypedRepository"
                : $"global::{entity.Namespace}.{entity.Name}TypedRepository";
            var safeInterfaces = new List<string>
            {
                $"global::LinKit.Data.IRepository<{entity.FullName}, {pkType}>",
            };
            if (
                customInterface is not null
                && customInterface.QueryMethods.Count == 0
                && !string.Equals(
                    customInterface.InterfaceFullName,
                    entity.RepositoryInterfaceFullName,
                    StringComparison.Ordinal
                )
            )
                safeInterfaces.Add(customInterface.InterfaceFullName);
            if (
                entity.RepositoryInterfaceFullName is not null
                && (customInterface is null || customInterface.QueryMethods.Count == 0)
            )
                safeInterfaces.Add(entity.RepositoryInterfaceFullName);

            sb.AppendLine(
                $"public sealed class {safeRepoName} : {string.Join(", ", safeInterfaces)}"
            );
            sb.AppendLine("{");
            sb.AppendLine($"    private readonly {typedRepoFullName} _inner;");
            sb.AppendLine($"    public {safeRepoName}({typedRepoFullName} inner) => _inner = inner;");
            sb.AppendLine(
                $"    public Task<{entity.FullName}?> GetByIdAsync({pkType} id, CancellationToken ct = default) => _inner.GetByIdAsync(id, ct);"
            );
            sb.AppendLine(
                $"    public Task<List<{entity.FullName}>> ListAsync(int skip = 0, int take = 100, CancellationToken ct = default) => _inner.ListAsync(skip, take, ct);"
            );
            sb.AppendLine(
                $"    public Task<PagedResult<{entity.FullName}>> GetPagedAsync(int pageNumber, int pageSize, CancellationToken ct = default) => _inner.GetPagedAsync(pageNumber, pageSize, ct);"
            );
            sb.AppendLine(
                $"    public async Task InsertAsync({entity.FullName} entity, CancellationToken ct = default) => await _inner.InsertAsync(entity, ct).ConfigureAwait(false);"
            );
            sb.AppendLine(
                $"    public Task InsertRangeAsync(IEnumerable<{entity.FullName}> entities, CancellationToken ct = default) => _inner.InsertRangeAsync(entities, ct);"
            );
            sb.AppendLine(
                $"    public Task UpdateAsync({entity.FullName} entity, CancellationToken ct = default) => _inner.UpdateAsync(entity, ct);"
            );
            sb.AppendLine(
                $"    public Task UpdateRangeAsync(IEnumerable<{entity.FullName}> entities, CancellationToken ct = default) => _inner.UpdateRangeAsync(entities, ct);"
            );
            sb.AppendLine(
                $"    public Task DeleteAsync({pkType} id, CancellationToken ct = default) => _inner.DeleteAsync(id, ct);"
            );
            sb.AppendLine(
                $"    public Task DeleteRangeAsync(IEnumerable<{pkType}> ids, CancellationToken ct = default) => _inner.DeleteRangeAsync(ids, ct);"
            );
            sb.AppendLine(
                $"    public Task<long> CountAsync(CancellationToken ct = default) => _inner.CountAsync(ct);"
            );
            sb.AppendLine(
                $"    public Task<bool> ExistsAsync({pkType} id, CancellationToken ct = default) => _inner.ExistsAsync(id, ct);"
            );
            sb.AppendLine(
                $"    public Task<List<{entity.FullName}>> QuerySqlAsync(string sql, object? parameters = null, CancellationToken ct = default) => throw new NotSupportedException(\"Use the typed repository for raw SQL so tenant and soft-delete guards are not bypassed.\");"
            );
            sb.AppendLine(
                $"    public Task<{entity.FullName}?> QuerySingleSqlAsync(string sql, object? parameters = null, CancellationToken ct = default) => throw new NotSupportedException(\"Use the typed repository for raw SQL so tenant and soft-delete guards are not bypassed.\");"
            );
            sb.AppendLine(
                "    public Task<int> ExecuteSqlAsync(string sql, object? parameters = null, CancellationToken ct = default) => throw new NotSupportedException(\"Use the typed repository or DataSession for raw SQL.\");"
            );
            sb.AppendLine(
                "    public Task<TScalar?> ExecuteScalarSqlAsync<TScalar>(string sql, object? parameters = null, CancellationToken ct = default) => throw new NotSupportedException(\"Use the typed repository or DataSession for raw SQL.\");"
            );
            sb.AppendLine(
                $"    public global::LinKit.Data.IFluentQuery<{entity.FullName}> Query() => throw new NotSupportedException(\"Use the typed repository Query() so tenant and soft-delete guards are not bypassed.\");"
            );
            sb.AppendLine(
                $"    public global::LinKit.Data.ILinKitQueryable<{entity.FullName}> Table => throw new NotSupportedException(\"Use the typed repository Table for tenant-safe queries.\");"
            );
            sb.AppendLine(
                $"    public global::LinKit.Data.ILinKitQueryable<{entity.FullName}> AsQueryable() => throw new NotSupportedException(\"Use the typed repository AsQueryable for tenant-safe queries.\");"
            );
            sb.AppendLine("}");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string GenerateMigrationsRegistry(
        List<MigrationModel> migrations,
        string generatedNamespace
    )
    {
        var sorted = migrations.OrderBy(m => m.Version, NaturalVersionComparer.Instance).ToList();
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using LinKit.Data;");
        sb.AppendLine("using LinKit.Data.Migrations;");
        sb.AppendLine();
        sb.AppendLine($"namespace {generatedNamespace};");
        sb.AppendLine();
        sb.AppendLine("public sealed class GeneratedMigrationRegistry : IMigrationRegistry");
        sb.AppendLine("{");
        sb.AppendLine(
            "    public IReadOnlyList<MigrationDescriptor> GetMigrations() => _migrations;"
        );
        sb.AppendLine();
        sb.AppendLine(
            "    private static readonly MigrationDescriptor[] _migrations = new MigrationDescriptor[]"
        );
        sb.AppendLine("    {");
        foreach (var m in sorted)
        {
            var versionLiteral = Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(
                m.Version ?? "",
                true
            );
            var descLiteral = Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(
                m.Description ?? "",
                true
            );
            sb.AppendLine(
                $"        new MigrationDescriptor({versionLiteral}, {descLiteral}, typeof({m.ClassFullName}), sp => (IMigration?)sp.GetService(typeof({m.ClassFullName})) ?? new {m.ClassFullName}()),"
            );
        }
        sb.AppendLine("    };");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private sealed class NaturalVersionComparer : IComparer<string?>
    {
        public static readonly NaturalVersionComparer Instance = new();
        private static readonly char[] Separators = ['.', '_', '-'];

        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y))
                return 0;
            if (x is null)
                return -1;
            if (y is null)
                return 1;

            var xParts = x.Split(Separators);
            var yParts = y.Split(Separators);
            int minLen = Math.Min(xParts.Length, yParts.Length);
            for (int i = 0; i < minLen; i++)
            {
                int cmp =
                    long.TryParse(xParts[i], out var xNum) && long.TryParse(yParts[i], out var yNum)
                        ? xNum.CompareTo(yNum)
                        : StringComparer.Ordinal.Compare(xParts[i], yParts[i]);
                if (cmp != 0)
                    return cmp;
            }
            return xParts.Length.CompareTo(yParts.Length);
        }
    }

    private static string GenerateDependencyInjection(
        List<EntityModel> entities,
        List<RepositoryInterfaceModel> repos,
        List<MigrationModel> migrations,
        List<DataContextModel> contexts,
        string rootNamespace,
        string generatedNamespace
    )
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine($"global using {generatedNamespace};");
        sb.AppendLine("using System;");
        sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
        sb.AppendLine("using LinKit.Data;");
        sb.AppendLine();
        sb.AppendLine($"namespace {generatedNamespace};");
        sb.AppendLine();
        sb.AppendLine("public static class LinKitDataGeneratedServiceExtensions");
        sb.AppendLine("{");
        sb.AppendLine(
            "    public static IServiceCollection AddLinKitData(this IServiceCollection services, Action<LinKitDataOptions> configure)"
        );
        sb.AppendLine("    {");
        sb.AppendLine("        services.AddLinKitDataCore(configure);");
        sb.AppendLine();

        if (entities.Count > 0)
        {
            var schemaProviderType = string.IsNullOrWhiteSpace(rootNamespace)
                ? "GeneratedTableSchemaProvider"
                : $"global::{generatedNamespace}.GeneratedTableSchemaProvider";
            sb.AppendLine(
                $"        services.AddSingleton<ITableSchemaProvider, {schemaProviderType}>();"
            );
            foreach (var entity in entities)
            {
                var pk = entity.PrimaryKey;
                var pkType = pk?.TypeFullName ?? "global::System.Guid";
                var repositoryType = string.IsNullOrWhiteSpace(rootNamespace)
                    ? $"{entity.Name}Repository"
                    : $"global::{rootNamespace}.{entity.Name}Repository";
                var safeRepositoryType = string.IsNullOrWhiteSpace(rootNamespace)
                    ? $"{entity.Name}SafeRepository"
                    : $"global::{rootNamespace}.{entity.Name}SafeRepository";
                var customInterface = repos.FirstOrDefault(r =>
                    r.EntityFullName == entity.FullName
                );
                bool customHasQueries = customInterface?.QueryMethods.Count > 0;
                // {Entity}Repository already honours [SoftDelete] across CRUD, paging, Query() and AsQueryable().
                // Route entities with [MultiTenant] or [ConcurrencyCheck] through {Entity}SafeRepository so tenant
                // isolation and optimistic concurrency cannot be bypassed.
                bool needsSafeRepository =
                    !string.IsNullOrEmpty(entity.TenantColumn)
                    || entity.Properties.Any(property => property.IsConcurrencyCheck);
                string defaultRepository = needsSafeRepository
                    ? safeRepositoryType
                    : repositoryType;

                // Default IRepository<Entity, TId> is the safe adapter for entities with tenant/soft-delete/version
                // guards. Plain entities keep the raw repository so Query/raw SQL remain available.
                sb.AppendLine(
                    $"        services.AddScoped<IRepository<{entity.FullName}, {pkType}>, {defaultRepository}>();"
                );

                // Typed AOT Repository (enforces tenant, soft-delete and optimistic concurrency).
                var typedRepoType = string.IsNullOrWhiteSpace(entity.Namespace)
                    ? $"{entity.Name}TypedRepository"
                    : $"{entity.Namespace}.{entity.Name}TypedRepository";
                sb.AppendLine($"        services.AddScoped<{typedRepoType}>();");

                // Raw repository stays registered for custom query interfaces that declare extra methods.
                sb.AppendLine($"        services.AddScoped<{repositoryType}>();");

                // Required by IMigrationContext.GetRepository so a code-first migration can build a repository bound to
                // the migration connection/transaction.
                var mapType = string.IsNullOrWhiteSpace(entity.Namespace)
                    ? $"{entity.Name}Map"
                    : $"{entity.Namespace}.{entity.Name}Map";
                sb.AppendLine(
                    $"        services.AddSingleton<EntityMap<{entity.FullName}, {pkType}>>({mapType}.Instance);"
                );

                if (entity.RepositoryInterfaceFullName is not null)
                {
                    string repositoryForInterface =
                        customHasQueries || !needsSafeRepository
                            ? repositoryType
                            : safeRepositoryType;
                    sb.AppendLine(
                        $"        services.AddScoped<{entity.RepositoryInterfaceFullName}, {repositoryForInterface}>();"
                    );
                }

                if (
                    customInterface != null
                    && customInterface.InterfaceFullName != entity.RepositoryInterfaceFullName
                )
                {
                    string repositoryForCustom =
                        customHasQueries || !needsSafeRepository
                            ? repositoryType
                            : safeRepositoryType;
                    sb.AppendLine(
                        $"        services.AddScoped<{customInterface.InterfaceFullName}, {repositoryForCustom}>();"
                    );
                }
            }
            sb.AppendLine();
        }

        if (contexts.Count > 0)
        {
            foreach (var ctx in contexts)
            {
                sb.AppendLine($"        services.AddScoped<{ctx.FullName}>();");
            }
            sb.AppendLine();
        }

        if (migrations.Count > 0)
        {
            var migrationRegistryType = string.IsNullOrWhiteSpace(rootNamespace)
                ? "GeneratedMigrationRegistry"
                : $"global::{generatedNamespace}.GeneratedMigrationRegistry";
            sb.AppendLine(
                $"        services.AddSingleton<LinKit.Data.Migrations.IMigrationRegistry, {migrationRegistryType}>();"
            );
            foreach (var m in migrations)
            {
                sb.AppendLine($"        services.AddTransient<{m.ClassFullName}>();");
            }
            sb.AppendLine();
        }

        sb.AppendLine("        return services;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string GetDbTypeString(PropertyModel p)
    {
        var clean = p.CleanTypeName.TrimEnd('?').Trim();
        if (
            clean.StartsWith("System.Nullable<", StringComparison.Ordinal)
            && clean.EndsWith(">", StringComparison.Ordinal)
        )
            clean = clean.Substring(16, clean.Length - 17).Trim();
        else if (
            clean.StartsWith("Nullable<", StringComparison.Ordinal)
            && clean.EndsWith(">", StringComparison.Ordinal)
        )
            clean = clean.Substring(9, clean.Length - 10).Trim();
        if (clean.StartsWith("System.", StringComparison.Ordinal))
            clean = clean.Substring(7);
        if (p.IsEnum)
            return "Int32";
        return clean switch
        {
            "short" or "Int16" => "Int16",
            "int" or "Int32" => "Int32",
            "long" or "Int64" => "Int64",
            "byte" or "Byte" => "Byte",
            "bool" or "Boolean" => "Boolean",
            "decimal" or "Decimal" => "Decimal",
            "float" or "Single" => "Single",
            "double" or "Double" => "Double",
            "Guid" => "Guid",
            "DateTime" => "DateTime2",
            "DateOnly" => "Date",
            "TimeOnly" => "Time",
            "DateTimeOffset" => "DateTimeOffset",
            "byte[]" => "Binary",
            _ => "String",
        };
    }

    private static string GenerateTypedORM(List<EntityModel> entities, string generatedNamespace)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using System.Data;");
        sb.AppendLine("using System.Data.Common;");
        sb.AppendLine("using System.Linq;");
        sb.AppendLine("using System.Threading;");
        sb.AppendLine("using System.Threading.Tasks;");
        sb.AppendLine("using LinKit.Data;");
        sb.AppendLine();

        var grouped = entities.GroupBy(e => e.Namespace, StringComparer.Ordinal);
        foreach (var group in grouped)
        {
            bool hasNamespace = !string.IsNullOrWhiteSpace(group.Key);
            if (hasNamespace)
            {
                sb.AppendLine($"namespace {group.Key}");
                sb.AppendLine("{");
            }

            foreach (var entity in group)
            {
                var pk = entity.PrimaryKey;
                var pkType = pk?.TypeFullName ?? "global::System.Guid";
                var pkProp = pk?.PropertyName ?? "Id";

                // 1. EntityMap
                sb.AppendLine(
                    $"public sealed class {entity.Name}Map : global::LinKit.Data.EntityMap<{entity.FullName}, {pkType}>"
                );
                sb.AppendLine("{");
                sb.AppendLine($"    public static {entity.Name}Map Instance {{ get; }} = new();");
                sb.AppendLine(
                    $"    public static readonly global::LinKit.Data.TableModel TableModel = new("
                );
                sb.AppendLine($"        \"{entity.TableName}\",");
                sb.AppendLine(
                    $"        {(entity.Schema != null ? $"\"{entity.Schema}\"" : "null")},"
                );
                sb.AppendLine(
                    "        global::System.Array.AsReadOnly(new global::LinKit.Data.ColumnModel[]"
                );
                sb.AppendLine("        {");
                for (int i = 0; i < entity.Properties.Count; i++)
                {
                    var p = entity.Properties[i];
                    var dbType = GetDbTypeString(p);
                    bool isPk =
                        p.IsPrimaryKey
                        || (entity.HasFallbackPrimaryKey && ReferenceEquals(entity.PrimaryKey, p));
                    bool isGen = p.IsAutoIncrement;
                    bool isCon = p.IsConcurrencyCheck;
                    bool isTenant =
                        !string.IsNullOrEmpty(entity.TenantColumn)
                        && (
                            string.Equals(
                                p.PropertyName,
                                entity.TenantColumn,
                                StringComparison.OrdinalIgnoreCase
                            )
                            || string.Equals(
                                p.ColumnName,
                                entity.TenantColumn,
                                StringComparison.OrdinalIgnoreCase
                            )
                        );
                    bool isSoft =
                        !string.IsNullOrEmpty(entity.SoftDeleteColumn)
                        && (
                            string.Equals(
                                p.PropertyName,
                                entity.SoftDeleteColumn,
                                StringComparison.OrdinalIgnoreCase
                            )
                            || string.Equals(
                                p.ColumnName,
                                entity.SoftDeleteColumn,
                                StringComparison.OrdinalIgnoreCase
                            )
                        );
                    sb.AppendLine(
                        $"            new(\"{p.ColumnName}\", global::System.Data.DbType.{dbType}, {(p.IsNullable ? "true" : "false")}, {(isPk ? "true" : "false")}, {(isGen ? "true" : "false")}, {(isCon ? "true" : "false")}, {(isTenant ? "true" : "false")}, {(isSoft ? "true" : "false")}, {p.MaxLength ?? 0}, {(p.Precision ?? 0)}, {(p.Scale ?? 0)}, {(p.IsJson ? "true" : "false")}),"
                    );
                }
                sb.AppendLine("        }));");
                sb.AppendLine();
                sb.AppendLine(
                    "    public override global::LinKit.Data.TableModel Model => TableModel;"
                );
                sb.AppendLine(
                    $"    public override {entity.FullName} Read(global::System.Data.Common.DbDataReader reader) => global::{generatedNamespace}.DataReaderGeneratedExtensions.Read{entity.Name}(reader);"
                );
                sb.AppendLine(
                    $"    public override object?[] Values({entity.FullName} entity) => new object?[]"
                );
                sb.AppendLine("    {");
                foreach (var p in entity.Properties)
                {
                    if (p.IsJson)
                    {
                        var context = string.IsNullOrWhiteSpace(p.JsonContextTypeFullName)
                            ? "global::LinKit.Data.LinKitDataJsonSerializerAccessor.Context"
                            : $"{p.JsonContextTypeFullName}.Default";
                        sb.AppendLine(
                            $"        global::LinKit.Data.DbValues.SerializeJson(entity.{p.PropertyName}, {context}),"
                        );
                    }
                    else
                    {
                        sb.AppendLine($"        entity.{p.PropertyName},");
                    }
                }
                sb.AppendLine("    };");
                sb.AppendLine(
                    $"    public override {pkType} Key({entity.FullName} entity) => entity.{pkProp};"
                );
                sb.AppendLine(
                    $"    public override void SetKey({entity.FullName} entity, object value) => entity.{pkProp} = global::LinKit.Data.DbValues.ConvertTo<{pkType}>(value);"
                );
                if (!string.IsNullOrEmpty(entity.TenantColumn))
                {
                    var tenantProperty = entity.Properties.FirstOrDefault(p =>
                        string.Equals(p.PropertyName, entity.TenantColumn, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(p.ColumnName, entity.TenantColumn, StringComparison.OrdinalIgnoreCase)
                    );
                    string propertyName = tenantProperty?.PropertyName ?? entity.TenantColumn!;
                    sb.AppendLine(
                        $"    public override void SetTenant({entity.FullName} entity, string value) => entity.{propertyName} = value;"
                    );
                }
                var versionProp = entity.Properties.FirstOrDefault(p => p.IsConcurrencyCheck);
                if (versionProp != null)
                {
                    // The concurrency token may be int/short/long; the EntityMap contract uses long, so cast to the
                    // declared property type instead of emitting an implicit long-to-int assignment.
                    sb.AppendLine(
                        $"    public override void SetVersion({entity.FullName} entity, long value) => entity.{versionProp.PropertyName} = ({versionProp.TypeFullName})value;"
                    );
                }
                sb.AppendLine(
                    $"    public override global::LinKit.Data.Table<{entity.FullName}> Table(string alias) => new {entity.Name}Table(alias);"
                );
                sb.AppendLine("}");
                sb.AppendLine();

                // 2. EntityTable
                sb.AppendLine(
                    $"public sealed class {entity.Name}Table : global::LinKit.Data.Table<{entity.FullName}>"
                );
                sb.AppendLine("{");
                foreach (var p in entity.Properties)
                {
                    sb.AppendLine(
                        $"    public global::LinKit.Data.Column<{p.TypeFullName}> {p.PropertyName} {{ get; }}"
                    );
                }
                sb.AppendLine(
                    $"    public override global::LinKit.Data.Projection<{entity.FullName}> Projection {{ get; }}"
                );
                sb.AppendLine();
                sb.AppendLine(
                    $"    public {entity.Name}Table(string alias = \"entity\") : base({entity.Name}Map.Instance.Model, alias)"
                );
                sb.AppendLine("    {");
                for (int i = 0; i < entity.Properties.Count; i++)
                {
                    var p = entity.Properties[i];
                    sb.AppendLine(
                        $"        {p.PropertyName} = new(alias, Model.Columns[{i}], static (reader, ordinal) => global::LinKit.Data.DbValues.Read<{p.TypeFullName}>(reader, ordinal));"
                    );
                }
                var colsList = string.Join(", ", entity.Properties.Select(p => p.PropertyName));
                sb.AppendLine(
                    $"        Projection = new(new global::LinKit.Data.SqlExpression[] {{ {colsList} }}, static reader => global::{generatedNamespace}.DataReaderGeneratedExtensions.Read{entity.Name}(reader));"
                );
                sb.AppendLine("    }");
                sb.AppendLine("}");
                sb.AppendLine();

                // 3. EntityOptionalTable
                sb.AppendLine($"public sealed class {entity.Name}OptionalTable");
                sb.AppendLine("{");
                foreach (var p in entity.Properties)
                {
                    var optType = p.TypeFullName.EndsWith("?", StringComparison.Ordinal)
                        ? p.TypeFullName
                        : p.TypeFullName + "?";
                    sb.AppendLine(
                        $"    public global::LinKit.Data.SqlExpression<{optType}> {p.PropertyName} {{ get; }}"
                    );
                }
                sb.AppendLine();
                sb.AppendLine($"    public {entity.Name}OptionalTable(string alias)");
                sb.AppendLine("    {");
                for (int i = 0; i < entity.Properties.Count; i++)
                {
                    var p = entity.Properties[i];
                    var optType = p.TypeFullName.EndsWith("?", StringComparison.Ordinal)
                        ? p.TypeFullName
                        : p.TypeFullName + "?";
                    sb.AppendLine(
                        $"        {p.PropertyName} = new global::LinKit.Data.Column<{optType}>(alias, {entity.Name}Map.Instance.Model.Columns[{i}] with {{ Nullable = true }}, static (reader, ordinal) => reader.IsDBNull(ordinal) ? default : global::LinKit.Data.DbValues.Read<{optType}>(reader, ordinal));"
                    );
                }
                sb.AppendLine("    }");
                sb.AppendLine("}");
                sb.AppendLine();

                // 4. EntityPatch
                var writable = entity
                    .Properties.Where(p =>
                        !p.IsPrimaryKey
                        && !p.IsAutoIncrement
                        && !p.IsConcurrencyCheck
                        && (
                            string.IsNullOrEmpty(entity.TenantColumn)
                            || (
                                p.PropertyName != entity.TenantColumn
                                && p.ColumnName != entity.TenantColumn
                            )
                        )
                        && (
                            string.IsNullOrEmpty(entity.SoftDeleteColumn)
                            || (
                                p.PropertyName != entity.SoftDeleteColumn
                                && p.ColumnName != entity.SoftDeleteColumn
                            )
                        )
                    )
                    .ToList();

                sb.AppendLine(
                    $"public sealed class {entity.Name}Patch : global::LinKit.Data.IUpdate<{entity.Name}Table>"
                );
                sb.AppendLine("{");
                foreach (var p in writable)
                {
                    sb.AppendLine(
                        $"    public global::LinKit.Data.PatchValue<{p.TypeFullName}> {p.PropertyName} {{ get; init; }}"
                    );
                }
                sb.AppendLine();
                sb.AppendLine(
                    $"    public global::LinKit.Data.Assignment[] Build({entity.Name}Table columns)"
                );
                sb.AppendLine("    {");
                sb.AppendLine(
                    "        var assignments = new global::System.Collections.Generic.List<global::LinKit.Data.Assignment>();"
                );
                foreach (var p in writable)
                {
                    sb.AppendLine(
                        $"        if ({p.PropertyName}.IsSet) assignments.Add(columns.{p.PropertyName}.Set({p.PropertyName}.Value));"
                    );
                }
                sb.AppendLine("        return assignments.ToArray();");
                sb.AppendLine("    }");
                sb.AppendLine("}");
                sb.AppendLine();

                // 5. EntityTypedRepository
                sb.AppendLine(
                    $"public sealed class {entity.Name}TypedRepository : global::LinKit.Data.Repository<{entity.FullName}, {pkType}>, global::LinKit.Data.IQuerySource<{entity.FullName}, {entity.Name}Table, {entity.Name}OptionalTable>"
                );
                sb.AppendLine("{");
                // The table accessor is immutable; building it once keeps Query() allocation-free apart from the
                // query builder itself (the base repository already caches its own accessor).
                sb.AppendLine(
                    $"    private readonly {entity.Name}Table _queryTable = new(\"entity\");"
                );
                sb.AppendLine(
                    $"    public {entity.Name}TypedRepository(global::LinKit.Data.DataSession session) : base(session, {entity.Name}Map.Instance) {{ }}"
                );
                sb.AppendLine(
                    $"    public new global::LinKit.Data.FluentQuery<{entity.FullName}, {entity.Name}Table> Query() => new(base.Query(), _queryTable);"
                );
                sb.AppendLine(
                    $"    public {entity.Name}Table CreateTable(string alias) => new(alias);"
                );
                sb.AppendLine(
                    $"    public {entity.Name}OptionalTable CreateOptionalTable(string alias) => new(alias);"
                );
                sb.AppendLine(
                    $"    public global::System.Threading.Tasks.Task<int> DeleteWhereAsync(global::System.Func<{entity.Name}Table, global::LinKit.Data.Predicate> predicate, global::System.Threading.CancellationToken ct = default)"
                );
                sb.AppendLine($"        => Query().Where(predicate).ExecuteDeleteAsync(ct: ct);");
                sb.AppendLine("}");
                sb.AppendLine();

                // 6. DataExtensions
                sb.AppendLine($"public static class {entity.Name}DataExtensions");
                sb.AppendLine("{");
                sb.AppendLine(
                    $"    public static global::LinKit.Data.FluentQuery<{entity.FullName}, {entity.Name}Table> Query(this {entity.Name}Table table, global::LinKit.Data.DataSession session)"
                );
                sb.AppendLine($"        => new {entity.Name}TypedRepository(session).Query();");
                sb.AppendLine(
                    $"    public static global::LinKit.Data.FluentQuery<{entity.FullName}, {entity.Name}Table> Query{entity.Name}(this global::LinKit.Data.DataSession session)"
                );
                sb.AppendLine($"        => new {entity.Name}TypedRepository(session).Query();");
                sb.AppendLine(
                    $"    public static global::LinKit.Data.FluentQuery<{entity.FullName}, {entity.Name}Table> From(this global::LinKit.Data.DataSession session, {entity.Name}Table table)"
                );
                sb.AppendLine($"        => new(session.From(table), table);");
                sb.AppendLine("}");
                sb.AppendLine();
            }

            if (hasNamespace)
            {
                sb.AppendLine("}");
                sb.AppendLine();
            }
        }

        return sb.ToString();
    }

    private static string GenerateContexts(
        List<DataContextModel> contexts,
        List<EntityModel> entities
    )
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System;");
        sb.AppendLine("using LinKit.Data;");
        sb.AppendLine();

        foreach (var ctx in contexts)
        {
            var contextEntities =
                ctx.EntityTypeNames.Count == 0
                    ? entities
                    : entities
                        .Where(entity =>
                            ctx.EntityTypeNames.Contains(entity.FullName, StringComparer.Ordinal)
                        )
                        .ToList();

            bool hasNamespace = !string.IsNullOrWhiteSpace(ctx.Namespace);
            if (hasNamespace)
            {
                sb.AppendLine($"namespace {ctx.Namespace}");
                sb.AppendLine("{");
            }

            sb.AppendLine($"public partial class {ctx.ClassName}");
            sb.AppendLine("{");
            sb.AppendLine("    public global::LinKit.Data.DataSession Session { get; }");
            foreach (var entity in contextEntities)
            {
                var repoType = string.IsNullOrWhiteSpace(entity.Namespace)
                    ? $"{entity.Name}TypedRepository"
                    : $"{entity.Namespace}.{entity.Name}TypedRepository";
                sb.AppendLine($"    public {repoType} {entity.Name} {{ get; }}");
            }
            sb.AppendLine();
            sb.AppendLine(
                "    public static global::LinKit.Data.SchemaSnapshot Schema { get; } = new(global::System.Array.AsReadOnly(new global::LinKit.Data.TableModel[]"
            );
            sb.AppendLine("    {");
            foreach (var entity in contextEntities)
            {
                var mapType = string.IsNullOrWhiteSpace(entity.Namespace)
                    ? $"{entity.Name}Map"
                    : $"{entity.Namespace}.{entity.Name}Map";
                sb.AppendLine($"        {mapType}.Instance.Model,");
            }
            sb.AppendLine("    }));");
            sb.AppendLine();
            sb.AppendLine($"    public {ctx.ClassName}(global::LinKit.Data.DataSession session)");
            sb.AppendLine("    {");
            sb.AppendLine("        global::System.ArgumentNullException.ThrowIfNull(session);");
            sb.AppendLine("        Session = session;");
            foreach (var entity in contextEntities)
            {
                var repoType = string.IsNullOrWhiteSpace(entity.Namespace)
                    ? $"{entity.Name}TypedRepository"
                    : $"{entity.Namespace}.{entity.Name}TypedRepository";
                sb.AppendLine($"        {entity.Name} = new {repoType}(session);");
            }
            sb.AppendLine("    }");
            sb.AppendLine("}");
            if (hasNamespace)
            {
                sb.AppendLine("}");
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string GenerateProjections(
        List<DataRecordModel> records,
        List<EntityModel> entities
    )
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System;");
        sb.AppendLine("using LinKit.Data;");
        sb.AppendLine();

        foreach (var record in records)
        {
            bool hasNamespace = !string.IsNullOrWhiteSpace(record.Namespace);
            if (hasNamespace)
            {
                sb.AppendLine($"namespace {record.Namespace}");
                sb.AppendLine("{");
            }

            sb.AppendLine(
                $"public sealed class {record.ClassName}Projection : global::LinKit.Data.IProjection<{record.FullName}>"
            );
            sb.AppendLine("{");
            foreach (var p in record.Properties)
            {
                sb.AppendLine(
                    $"    public required global::LinKit.Data.SqlExpression<{p.TypeFullName}> {p.PropertyName} {{ get; init; }}"
                );
            }
            var fields = string.Join(", ", record.Properties.Select(p => p.PropertyName));
            sb.AppendLine(
                $"    public global::LinKit.Data.Projection<{record.FullName}> Build() => Create({fields});"
            );
            sb.AppendLine();
            var fieldParams = string.Join(
                ", ",
                record.Properties.Select(
                    (p, i) => $"global::LinKit.Data.SqlExpression<{p.TypeFullName}> field{i}"
                )
            );
            var fieldArgs = string.Join(", ", record.Properties.Select((_, i) => $"field{i}"));
            sb.AppendLine(
                $"    public static global::LinKit.Data.Projection<{record.FullName}> Create({fieldParams}) =>"
            );
            sb.AppendLine(
                $"        new(new global::LinKit.Data.SqlExpression[] {{ {fieldArgs} }}, static reader => new {record.FullName}"
            );
            sb.AppendLine("        {");
            for (int i = 0; i < record.Properties.Count; i++)
            {
                var p = record.Properties[i];
                sb.AppendLine(
                    $"            {p.PropertyName} = global::LinKit.Data.DbValues.Read<{p.TypeFullName}>(reader, {i}),"
                );
            }
            sb.AppendLine("        });");

            foreach (var entity in entities)
            {
                var matches = new List<string>();
                bool matchAll = true;
                foreach (var rp in record.Properties)
                {
                    var ep = entity.Properties.FirstOrDefault(p =>
                        string.Equals(
                            p.PropertyName,
                            rp.PropertyName,
                            StringComparison.OrdinalIgnoreCase
                        )
                    );
                    if (ep != null)
                    {
                        matches.Add($"columns.{ep.PropertyName}");
                    }
                    else
                    {
                        matchAll = false;
                        break;
                    }
                }
                if (matchAll && matches.Count == record.Properties.Count)
                {
                    var tblType = string.IsNullOrWhiteSpace(entity.Namespace)
                        ? $"{entity.Name}Table"
                        : $"{entity.Namespace}.{entity.Name}Table";
                    sb.AppendLine(
                        $"    public static global::LinKit.Data.Projection<{record.FullName}> From({tblType} columns) => Create({string.Join(", ", matches)});"
                    );
                }
            }

            sb.AppendLine("}");
            if (hasNamespace)
            {
                sb.AppendLine("}");
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static DataRecordModel? GetDataRecordSemanticModel(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol classSymbol)
            return null;

        var attr = classSymbol
            .GetAttributes()
            .FirstOrDefault(a =>
                (IsLinKitAttribute(a, "DataRecordAttribute") || IsLinKitAttribute(a, "DataRecord"))
                || a.AttributeClass?.ToDisplayString()
                    is "LinKit.Data.DataRecordAttribute"
                        or "LinKit.Data.DataRecord"
            );
        if (attr == null)
            return null;

        var properties = new List<PropertyModel>();
        var metadataBaseTypeNames = new List<string>();
        // Walk the whole base chain so a [DataRecord] DTO projects inherited columns too; without this the
        // generated projection silently drops every member declared above the annotated type.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var currentSymbol = classSymbol;
        while (currentSymbol is not null && currentSymbol.SpecialType == SpecialType.None)
        {
            var levelStart = properties.Count;
            var isBaseLevel = !SymbolEqualityComparer.Default.Equals(currentSymbol, classSymbol);
            foreach (var member in currentSymbol.GetMembers().OfType<IPropertySymbol>())
            {
                if (member.IsStatic || member.DeclaredAccessibility != Accessibility.Public)
                    continue;
                if (member.GetMethod == null)
                    continue;
                if (!seen.Add(member.Name))
                    continue; // derived declarations win over shadowed base members
                properties.Add(
                    new PropertyModel
                    {
                        PropertyName = member.Name,
                        ColumnName = member.Name,
                        TypeFullName = member.Type.ToDisplayString(FullyQualifiedNullableFormat),
                        CleanTypeName = member.Type.ToDisplayString(),
                    }
                );
            }
            // Base-class members go before derived ones, matching the entity mapper ordering.
            if (levelStart > 0 && properties.Count > levelStart)
            {
                if (isBaseLevel && !BaseTypeIsDeclaredInCompilation(currentSymbol))
                    metadataBaseTypeNames.Add(currentSymbol.ToDisplayString());
                var block = properties.GetRange(levelStart, properties.Count - levelStart);
                properties.RemoveRange(levelStart, block.Count);
                properties.InsertRange(0, block);
            }
            currentSymbol = currentSymbol.BaseType;
        }

        return new DataRecordModel
        {
            ClassName = classSymbol.Name,
            FullName = classSymbol.ToDisplayString(),
            Namespace = classSymbol.ContainingNamespace.IsGlobalNamespace
                ? ""
                : classSymbol.ContainingNamespace.ToDisplayString(),
            Properties = properties,
            MetadataBaseTypeNames = metadataBaseTypeNames,
            Location = classSymbol.Locations.FirstOrDefault(),
        };
    }

    /// <summary>
    /// True when the type is declared in source. Base types loaded from a referenced assembly expose metadata only
    /// (no declaring syntax references), which is what <c>LNKDATA006</c> warns about.
    /// </summary>
    private static bool BaseTypeIsDeclaredInCompilation(INamedTypeSymbol type) =>
        type.DeclaringSyntaxReferences.Length > 0;

    /// <summary>
    /// Matches an attribute by its <c>LinKit.Data</c> namespace and name. Matching the simple name alone treats
    /// <c>System.ComponentModel.DataAnnotations.Schema.TableAttribute</c>, <c>MaxLengthAttribute</c> and
    /// <c>ForeignKeyAttribute</c> as LinKit attributes, which silently turns an EF/validation entity into an entity
    /// whose foreign key is interpreted as a SQL table name.
    /// </summary>
    private static bool IsLinKitAttribute(AttributeData attribute, string name)
    {
        var attributeClass = attribute.AttributeClass;
        return attributeClass is not null
            && attributeClass.Name == name
            && attributeClass.ContainingNamespace?.ToDisplayString() == "LinKit.Data";
    }

    private static DataContextModel? GetDataContextSemanticModel(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol classSymbol)
            return null;

        var attr = classSymbol
            .GetAttributes()
            .FirstOrDefault(a =>
                (IsLinKitAttribute(a, "DataContextAttribute") || IsLinKitAttribute(a, "DataContext"))
                || a.AttributeClass?.ToDisplayString()
                    is "LinKit.Data.DataContextAttribute"
                        or "LinKit.Data.DataContext"
            );
        if (attr == null)
            return null;

        var entityTypeNames = attr
            .ConstructorArguments.Where(argument => argument.Kind == TypedConstantKind.Array)
            .SelectMany(argument => argument.Values)
            .Select(argument => argument.Value as ITypeSymbol)
            .Where(type => type is not null)
            .Select(type => type!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return new DataContextModel
        {
            ClassName = classSymbol.Name,
            FullName = classSymbol.ToDisplayString(),
            Namespace = classSymbol.ContainingNamespace.IsGlobalNamespace
                ? ""
                : classSymbol.ContainingNamespace.ToDisplayString(),
            EntityTypeNames = entityTypeNames,
            Location = classSymbol.Locations.FirstOrDefault(),
        };
    }

    private static string GenerateRepositoryInterfaces(List<EntityModel> entities)
    {
        var repositories = entities
            .Where(entity => entity.RepositoryInterfaceFullName is not null)
            .ToList();
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();

        foreach (var entity in repositories)
        {
            if (!string.IsNullOrWhiteSpace(entity.RepositoryInterfaceNamespace))
            {
                sb.AppendLine($"namespace {entity.RepositoryInterfaceNamespace}");
                sb.AppendLine("{");
            }

            var indent = string.IsNullOrWhiteSpace(entity.RepositoryInterfaceNamespace)
                ? ""
                : "    ";
            var pkType = entity.PrimaryKey?.TypeFullName ?? "global::System.Guid";
            sb.AppendLine(
                $"{indent}public partial interface {entity.RepositoryInterfaceName} : global::LinKit.Data.IRepository<{entity.FullName}, {pkType}>"
            );
            sb.AppendLine($"{indent}{{");
            sb.AppendLine($"{indent}}}");

            if (!string.IsNullOrWhiteSpace(entity.RepositoryInterfaceNamespace))
                sb.AppendLine("}");

            sb.AppendLine();
        }

        return sb.ToString();
    }

    private class EntityModel
    {
        public string Name { get; set; } = string.Empty;
        public string Namespace { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public string AssemblyName { get; set; } = string.Empty;
        public string? RepositoryInterfaceName { get; set; }
        public string? RepositoryInterfaceNamespace { get; set; }
        public string? RepositoryInterfaceFullName =>
            RepositoryInterfaceName is null ? null
            : string.IsNullOrWhiteSpace(RepositoryInterfaceNamespace)
                ? $"global::{RepositoryInterfaceName}"
            : $"global::{RepositoryInterfaceNamespace}.{RepositoryInterfaceName}";
        public string TableName { get; set; } = string.Empty;
        public string? Schema { get; set; }
        public string? TableComment { get; set; }
        public List<CheckConstraintModel> CheckConstraints { get; set; } =
            new List<CheckConstraintModel>();
        public List<CompositeIndexModel> CompositeIndexes { get; set; } =
            new List<CompositeIndexModel>();
        public string? SoftDeleteColumn { get; set; }
        public string? TenantColumn { get; set; }
        public Location? Location { get; set; }
        public bool HasFallbackPrimaryKey { get; set; }
        public List<PropertyModel> Properties { get; set; } = new List<PropertyModel>();
        public PropertyModel? PrimaryKey { get; set; }

        /// <summary>
        /// Returns a shallow copy whose repository contract lives in <paramref name="repositoryNamespace"/>. The lists
        /// are shared because generation never mutates them; the original pipeline model stays untouched, so its
        /// structural comparer sees the same values on every run.
        /// </summary>
        internal EntityModel WithRepositoryNamespace(string repositoryNamespace)
        {
            var copy = (EntityModel)MemberwiseClone();
            copy.RepositoryInterfaceNamespace = repositoryNamespace;
            return copy;
        }
    }

    private class CompositeIndexModel
    {
        public string IndexName { get; set; } = string.Empty;
        public List<string> ColumnNames { get; set; } = new List<string>();
        public bool IsUnique { get; set; }
    }

    private class CheckConstraintModel
    {
        public string SqlExpression { get; set; } = string.Empty;
        public string? Name { get; set; }
    }

    private class PropertyModel
    {
        public string PropertyName { get; set; } = string.Empty;
        public string ColumnName { get; set; } = string.Empty;
        public string TypeFullName { get; set; } = string.Empty;
        public string CleanTypeName { get; set; } = string.Empty;
        public string UnderlyingClrTypeName { get; set; } = string.Empty;
        public bool IsPrimaryKey { get; set; }
        public bool IsAutoIncrement { get; set; }
        public bool IsNullable { get; set; }
        public bool IsIndexed { get; set; }
        public bool IsUniqueIndex { get; set; }
        public string? IndexName { get; set; }
        public string? CustomSqlType { get; set; }

        public int? MaxLength { get; set; }
        public bool IsFixedLength { get; set; }
        public int? Precision { get; set; }
        public int? Scale { get; set; }
        public string? DefaultValueSql { get; set; }
        public bool IsUnicode { get; set; } = true;
        public bool IsJson { get; set; }
        public bool IsConcurrencyCheck { get; set; }
        public string? Comment { get; set; }

        public string? ForeignKeyTargetTable { get; set; }
        public string? ForeignKeyTargetColumn { get; set; }
        public int? ForeignKeyOnDelete { get; set; }
        public bool IsEnum { get; set; }
        public string? JsonContextTypeFullName { get; set; }
    }

    private class RepositoryInterfaceModel
    {
        public string InterfaceName { get; set; } = string.Empty;
        public string InterfaceFullName { get; set; } = string.Empty;
        public string EntityFullName { get; set; } = string.Empty;
        public string IdTypeFullName { get; set; } = string.Empty;
        public List<MethodQueryModel> QueryMethods { get; set; } = new List<MethodQueryModel>();
    }

    private class MethodQueryModel
    {
        public string MethodName { get; set; } = string.Empty;
        public string ReturnTypeFullName { get; set; } = string.Empty;
        public bool ReturnsList { get; set; }
        public string? CustomSql { get; set; }
        public List<ParameterModel> Parameters { get; set; } = new List<ParameterModel>();
    }

    private class ParameterModel
    {
        public string Name { get; set; } = string.Empty;
        public string TypeFullName { get; set; } = string.Empty;
    }

    private class MigrationModel
    {
        public string ClassFullName { get; set; } = string.Empty;
        public string ClassName { get; set; } = string.Empty;
        public string AssemblyName { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
    }

    private class DataRecordModel
    {
        public string ClassName { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public string Namespace { get; set; } = string.Empty;
        public List<PropertyModel> Properties { get; set; } = new List<PropertyModel>();
        public List<string> MetadataBaseTypeNames { get; set; } = new List<string>();
        public Location? Location { get; set; }
    }

    private class DataContextModel
    {
        public string ClassName { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public string Namespace { get; set; } = string.Empty;
        public List<string> EntityTypeNames { get; set; } = new();
        public Location? Location { get; set; }
    }
}
