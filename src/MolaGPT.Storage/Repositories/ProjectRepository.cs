using Dapper;

namespace MolaGPT.Storage.Repositories;

public sealed class ProjectRepository
{
    private readonly MolaGptDatabase _db;
    public ProjectRepository(MolaGptDatabase db) => _db = db;

    /// <summary>Every project, removed ones included: their conversations still work
    /// in the folder.</summary>
    public IReadOnlyList<ProjectRow> ListAll()
    {
        using var conn = _db.Open();
        return conn.Query<ProjectRow>(
            "SELECT id AS Id, name AS Name, path AS Path, extra_paths AS ExtraPathsJson, created_at AS CreatedAt, updated_at AS UpdatedAt, " +
            "deleted_at AS DeletedAt FROM projects ORDER BY created_at DESC").ToList();
    }

    public void Upsert(ProjectRow row)
    {
        using var conn = _db.Open();
        conn.Execute(
            @"INSERT INTO projects (id, name, path, extra_paths, created_at, updated_at, deleted_at)
              VALUES (@Id, @Name, @Path, @ExtraPathsJson, @CreatedAt, @UpdatedAt, @DeletedAt)
              ON CONFLICT(id) DO UPDATE SET
                name=excluded.name, path=excluded.path, extra_paths=excluded.extra_paths,
                updated_at=excluded.updated_at, deleted_at=excluded.deleted_at", row);
    }
}
