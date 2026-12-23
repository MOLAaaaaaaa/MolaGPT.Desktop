-- A project's folders besides its main one (projects.path), as a JSON array.
ALTER TABLE projects ADD COLUMN extra_paths TEXT NOT NULL DEFAULT '[]';
