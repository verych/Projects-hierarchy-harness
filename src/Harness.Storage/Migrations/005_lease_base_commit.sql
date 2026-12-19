-- 005: each worktree remembers the source commit it was created from (the project commit moves on).
ALTER TABLE WorkspaceLease ADD COLUMN BaseCommit TEXT NULL;
