using System;
using System.Collections.Generic;

namespace LinKit.Data.Migrations;

/// <summary>
/// Snapshot of one compiled migration together with its applied state in the <c>__linkit_migrations</c> history table.
/// </summary>
public sealed class MigrationStatus
{
    /// <summary>Creates a migration status snapshot.</summary>
    /// <param name="version">Unique migration version from <see cref="MigrationAttribute.Version"/>.</param>
    /// <param name="description">Human-readable migration description.</param>
    /// <param name="migrationType">CLR type implementing the migration.</param>
    /// <param name="isApplied">Whether the migration has been recorded in the history table.</param>
    /// <param name="appliedAt">Timestamp recorded in the history table, or <see langword="null"/> when pending.</param>
    /// <param name="executionTimeMs">Recorded execution duration in milliseconds, or zero when pending.</param>
    /// <exception cref="ArgumentNullException"><paramref name="version"/>, <paramref name="description"/> or <paramref name="migrationType"/> is <see langword="null"/>.</exception>
    public MigrationStatus(
        string version,
        string description,
        Type migrationType,
        bool isApplied,
        DateTimeOffset? appliedAt,
        long executionTimeMs
    )
    {
        Version = version ?? throw new ArgumentNullException(nameof(version));
        Description = description ?? throw new ArgumentNullException(nameof(description));
        MigrationType = migrationType ?? throw new ArgumentNullException(nameof(migrationType));
        IsApplied = isApplied;
        AppliedAt = appliedAt;
        ExecutionTimeMs = executionTimeMs;
    }

    /// <summary>Unique migration version used for ordering and history lookup.</summary>
    public string Version { get; }

    /// <summary>Human-readable description of the migration.</summary>
    public string Description { get; }

    /// <summary>CLR type that implements the migration.</summary>
    public Type MigrationType { get; }

    /// <summary>Whether the migration has already been recorded as applied.</summary>
    public bool IsApplied { get; }

    /// <summary>UTC timestamp when the migration was applied, or <see langword="null"/> when pending.</summary>
    public DateTimeOffset? AppliedAt { get; }

    /// <summary>Execution time recorded for the applied migration in milliseconds; zero when pending.</summary>
    public long ExecutionTimeMs { get; }
}

/// <summary>
/// Result returned by a migration run, including how many migrations were applied and the resulting status list.
/// </summary>
public sealed class MigrationRunResult
{
    /// <summary>Creates a migration run result.</summary>
    /// <param name="appliedCount">Number of migrations applied during this run.</param>
    /// <param name="migrations">Status of every compiled migration after the run.</param>
    /// <exception cref="ArgumentNullException"><paramref name="migrations"/> is <see langword="null"/>.</exception>
    public MigrationRunResult(int appliedCount, IReadOnlyList<MigrationStatus> migrations)
    {
        AppliedCount = appliedCount;
        Migrations = migrations ?? throw new ArgumentNullException(nameof(migrations));
    }

    /// <summary>Number of migrations applied during this run.</summary>
    public int AppliedCount { get; }

    /// <summary>Status of every compiled migration after the run.</summary>
    public IReadOnlyList<MigrationStatus> Migrations { get; }
}
