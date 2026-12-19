-- 004: explicit worktree parent and unique unreleased paths.
ALTER TABLE Workspace ADD COLUMN WorktreeRoot TEXT NULL;
CREATE UNIQUE INDEX UX_WorkspaceLease_ActivePath ON WorkspaceLease(Path COLLATE NOCASE) WHERE State <> 'Released';
