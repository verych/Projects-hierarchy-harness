-- One journal for legacy JSON commands and future MCP/HTTP calls. No second tool queue.
ALTER TABLE ToolInvocation ADD COLUMN CommandId TEXT NULL;
ALTER TABLE ToolInvocation ADD COLUMN RequestHash TEXT NULL;
ALTER TABLE ToolInvocation ADD COLUMN PolicyVersion INTEGER NULL;
ALTER TABLE ToolInvocation ADD COLUMN ApprovalId TEXT NULL REFERENCES Approval(Id);
ALTER TABLE ToolInvocation ADD COLUMN ArgumentsJson TEXT NULL;
ALTER TABLE ToolInvocation ADD COLUMN OutcomeJson TEXT NULL;
CREATE UNIQUE INDEX UX_ToolInvocation_Run_Command
    ON ToolInvocation(RunId, CommandId) WHERE CommandId IS NOT NULL;
ALTER TABLE Approval ADD COLUMN ToolInvocationId TEXT NULL REFERENCES ToolInvocation(Id);

-- Old approvals did not retain the original arguments. They cannot be safely replayed by Core.
UPDATE Approval SET State = 'Expired' WHERE State IN ('Pending', 'Approved');
