-- 011: project mode "in place" (plan 18.5): several employees write into the source folder, conflicts are
-- caught by the file version; no write lease. Existing projects keep their mode (shared owner or worktree).
ALTER TABLE Workspace ADD COLUMN InPlace INTEGER NOT NULL DEFAULT 0;
