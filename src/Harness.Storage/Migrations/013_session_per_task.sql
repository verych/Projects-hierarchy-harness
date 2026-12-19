-- 013: a provider session (Claude, Codex) belongs to one user task. A new task starts a new session, so the
-- model does not resume the conversation of another task. Old sessions have no task and are not resumed again.
ALTER TABLE AgentSession ADD COLUMN RootTicketId TEXT NULL;
