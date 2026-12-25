using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using LinKit.Data.Dialects;
using Microsoft.Extensions.DependencyInjection;

namespace LinKit.Data.Migrations;

/// <summary>
/// Default <see cref="IMigrationContext"/> passed to migrations during their up or down execution.
/// </summary>
/// <remarks>
/// Parameters must be supplied as a dictionary or a sequence of key/value tuples; anonymous objects are rejected so
/// migrations stay Native AOT compatible.
/// </remarks>
public sealed class MigrationContext : IMigrationContext
{
    private readonly ISqlDialect _sqlDialect;
    private readonly ConcurrentDictionary<(Type Entity, string? Tenant), object> _repositories = new();
    private string? _currentTenant;

    /// <inheritdoc/>
    public DbConnection Connection { get; }

    /// <inheritdoc/>
    public DbTransaction? Transaction { get; }

    /// <inheritdoc/>
    public DatabaseDialect Dialect { get; }

    /// <inheritdoc/>
    public IServiceProvider Services { get; }

    /// <summary>Creates the context.</summary>
    /// <param name="connection">Open connection the migration runs on.</param>
    /// <param name="transaction">Transaction wrapping the migration, or <see langword="null"/> for none.</param>
    /// <param name="dialect">Dialect of the database being migrated.</param>
    /// <param name="services">Service provider of the migration scope.</param>
    /// <exception cref="ArgumentNullException"><paramref name="connection"/> or <paramref name="services"/> is <see langword="null"/>.</exception>
    public MigrationContext(
        DbConnection connection,
        DbTransaction? transaction,
        DatabaseDialect dialect,
        IServiceProvider services
    )
    {
        Connection = connection ?? throw new ArgumentNullException(nameof(connection));
        Transaction = transaction;
        Dialect = dialect;
        Services = services ?? throw new ArgumentNullException(nameof(services));
        _sqlDialect = SqlDialectFactory.GetDialect(dialect);
    }

    /// <inheritdoc/>
    public async Task<int> ExecuteSqlAsync(
        string sql,
        object? parameters = null,
        CancellationToken ct = default
    )
    {
        if (string.IsNullOrWhiteSpace(sql))
            return 0;

        await using var cmd = Connection.CreateCommand();
        cmd.Transaction = Transaction;
        cmd.CommandText = sql;
        AttachParameters(cmd, parameters);

        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <inheritdoc/>
    public async Task<List<T>> QuerySqlAsync<T>(
        string sql,
        Func<DbDataReader, T> map,
        object? parameters = null,
        CancellationToken ct = default
    )
    {
        await using var cmd = Connection.CreateCommand();
        cmd.Transaction = Transaction;
        cmd.CommandText = sql;
        AttachParameters(cmd, parameters);

        var list = new List<T>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(map(reader));
        }
        return list;
    }

    /// <inheritdoc/>
    public async Task<object?> ExecuteScalarAsync(
        string sql,
        object? parameters = null,
        CancellationToken ct = default
    )
    {
        await using var cmd = Connection.CreateCommand();
        cmd.Transaction = Transaction;
        cmd.CommandText = sql;
        AttachParameters(cmd, parameters);

        var res = await cmd.ExecuteScalarAsync(ct);
        return res == DBNull.Value ? null : res;
    }

    /// <inheritdoc/>
    public async Task<bool> ExistsAsync(
        string tableName,
        string whereCondition,
        object? parameters = null,
        CancellationToken ct = default
    )
    {
        var quotedTable = _sqlDialect.QuoteIdentifier(tableName);
        var whereClause = !string.IsNullOrWhiteSpace(whereCondition)
            ? $" WHERE {whereCondition}"
            : "";
        var sql = Dialect switch
        {
            DatabaseDialect.SqlServer => $"SELECT TOP 1 1 FROM {quotedTable}{whereClause}",
            DatabaseDialect.Oracle =>
                $"SELECT 1 FROM {quotedTable}{whereClause} FETCH FIRST 1 ROWS ONLY",
            _ => $"SELECT 1 FROM {quotedTable}{whereClause} LIMIT 1",
        };

        var res = await ExecuteScalarAsync(sql, parameters, ct);
        return res != null;
    }

    /// <inheritdoc/>
    public async Task<bool> ExistsAsync<TEntity>(
        System.Linq.Expressions.Expression<Func<TEntity, bool>> predicate,
        CancellationToken ct = default
    )
        where TEntity : class
    {
        var schemaProvider = Services.GetService<ITableSchemaProvider>();
        var table = schemaProvider
            ?.GetTables()
            .FirstOrDefault(t => t.EntityType == typeof(TEntity));
        var tableName = table?.TableName ?? typeof(TEntity).Name;

        var propToCol =
            table != null
                ? System.Linq.Enumerable.ToDictionary(
                    table.Columns,
                    c => c.PropertyName,
                    c => c.ColumnName,
                    StringComparer.OrdinalIgnoreCase
                )
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var translator = new LinKit.Data.Linq.ExpressionSqlTranslator(Dialect, propToCol);
        var translated = translator.Translate(predicate);

        var quotedTable = _sqlDialect.QuoteIdentifier(tableName);
        var whereClause = !string.IsNullOrWhiteSpace(translated.WhereSql)
            ? $" WHERE {translated.WhereSql}"
            : "";

        var sql = Dialect switch
        {
            DatabaseDialect.SqlServer => $"SELECT TOP 1 1 FROM {quotedTable}{whereClause}",
            DatabaseDialect.Oracle =>
                $"SELECT 1 FROM {quotedTable}{whereClause} FETCH FIRST 1 ROWS ONLY",
            _ => $"SELECT 1 FROM {quotedTable}{whereClause} LIMIT 1",
        };

        var res = await ExecuteScalarAsync(sql, translated.Parameters, ct);
        return res != null;
    }

    /// <inheritdoc/>
    public IRepository<TEntity, TId> GetRepository<TEntity, TId>()
        where TEntity : class => GetRepository<TEntity, TId>(_currentTenant);

    /// <inheritdoc/>
    public IRepository<TEntity, TId> GetRepository<TEntity, TId>(string? tenantId)
        where TEntity : class
    {
        // The DI adapter does not accept a tenant override. Silently ignoring it would look like isolation while
        // writing as the ambient tenant, so fail explicitly and point at the transactional migration repository.
        if (!string.IsNullOrWhiteSpace(tenantId))
            throw new NotSupportedException(
                "GetRepository(tenantId) cannot bind a tenant. Use GetMigrationRepository<TEntity,TId>(tenantId) for a "
                    + "repository bound to the migration connection/transaction and the requested tenant."
            );

        return Services.GetRequiredService<IRepository<TEntity, TId>>();
    }

    /// <inheritdoc/>
    public Repository<TEntity, TId> GetMigrationRepository<TEntity, TId>(string? tenantId = null)
        where TEntity : class
    {
        string? effectiveTenant = tenantId ?? _currentTenant;
        if (_repositories.TryGetValue((typeof(TEntity), effectiveTenant), out object? cached))
            return (Repository<TEntity, TId>)cached;

        EntityMap<TEntity, TId> map =
            Services.GetService<EntityMap<TEntity, TId>>()
            ?? throw new InvalidOperationException(
                $"No entity map is registered for '{typeof(TEntity).FullName}'. Reference the assembly that declares the "
                    + "entity so LinKit.Data.Generator can emit its EntityMap."
            );

        // The session borrows the migration connection/transaction and never opens or disposes them, so a code-first
        // seed joins the migration transaction instead of silently writing on a second connection. Carry the host's
        // command configurator so Oracle binds by name exactly like the application session.
        LinKitDataOptions? dataOptions = Services.GetService<LinKitDataOptions>();
        var session = new DataSession(
            Connection,
            Transaction,
            new SqlDialect(ToDatabaseKind(Dialect)),
            effectiveTenant,
            dataOptions?.CommandConfigurator
        );
        var repository = new Repository<TEntity, TId>(session, map);
        _repositories[(typeof(TEntity), effectiveTenant)] = repository;
        return repository;
    }

    /// <inheritdoc/>
    public IDisposable UseTenant(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        string? previous = _currentTenant;
        _currentTenant = tenantId;
        return new TenantScope(this, previous);
    }

    private static DatabaseKind ToDatabaseKind(DatabaseDialect dialect) =>
        dialect switch
        {
            DatabaseDialect.Sqlite => DatabaseKind.Sqlite,
            DatabaseDialect.PostgreSql => DatabaseKind.PostgreSql,
            DatabaseDialect.SqlServer => DatabaseKind.SqlServer,
            DatabaseDialect.MySql => DatabaseKind.MySql,
            DatabaseDialect.Oracle => DatabaseKind.Oracle,
            _ => throw new NotSupportedException($"Unsupported migration dialect '{dialect}'."),
        };

    private sealed class TenantScope(MigrationContext context, string? previous) : IDisposable
    {
        public void Dispose() => context._currentTenant = previous;
    }

    /// <inheritdoc/>
    public Task RenameColumnAsync(
        string tableName,
        string oldColumnName,
        string newColumnName,
        CancellationToken ct = default
    )
    {
        var sql = _sqlDialect.GenerateRenameColumnSql(tableName, oldColumnName, newColumnName);
        return ExecuteSqlAsync(sql, null, ct);
    }

    /// <inheritdoc/>
    public Task DropColumnAsync(string tableName, string columnName, CancellationToken ct = default)
    {
        var sql = _sqlDialect.GenerateDropColumnSql(tableName, columnName);
        return ExecuteSqlAsync(sql, null, ct);
    }

    /// <inheritdoc/>
    public Task RenameTableAsync(
        string oldTableName,
        string newTableName,
        CancellationToken ct = default
    )
    {
        var sql = _sqlDialect.GenerateRenameTableSql(oldTableName, newTableName);
        return ExecuteSqlAsync(sql, null, ct);
    }

    /// <inheritdoc/>
    public Task DropTableAsync(string tableName, CancellationToken ct = default)
    {
        var sql = _sqlDialect.GenerateDropTableSql(tableName);
        return ExecuteSqlAsync(sql, null, ct);
    }

    private void AttachParameters(DbCommand cmd, object? parameters)
    {
        if (parameters == null)
            return;
        var prefix = Dialect == DatabaseDialect.Oracle ? ":" : "@";

        if (parameters is IEnumerable<(string Key, object? Value)> tupleParams)
        {
            foreach (var (key, value) in tupleParams)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = prefix + key.TrimStart('@', ':');
                p.Value = value ?? DBNull.Value;
                cmd.Parameters.Add(p);
            }
            return;
        }

        if (parameters is IEnumerable<KeyValuePair<string, object?>> kvpParams)
        {
            foreach (var kvp in kvpParams)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = prefix + kvp.Key.TrimStart('@', ':');
                p.Value = kvp.Value ?? DBNull.Value;
                cmd.Parameters.Add(p);
            }
            return;
        }

        throw new NotSupportedException(
            $"[LinKit Native AOT] Passing anonymous object '{parameters.GetType().FullName}' to parameters is not supported in Native AOT mode. "
                + "Please pass Dictionary<string, object?> or IEnumerable<(string, object?)> instead."
        );
    }
}
