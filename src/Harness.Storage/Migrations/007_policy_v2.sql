-- Permission policy v2 (spec 12 section 4, plan 17.1). Old grants are converted without widening:
-- Read stays Allow only together with ReadFile, Write becomes Ask (old WriteFile always needed an
-- approval) only together with WriteFile, Delete is Deny, Git is closed and Execute never becomes a
-- shell profile. A ListFiles-only grant becomes Read=Deny: a narrowing, never an extension.
ALTER TABLE PermissionPolicy ADD COLUMN RulesJson TEXT NULL;

UPDATE PermissionPolicy SET
    RulesJson = json_object(
        'folders', json((SELECT json_group_array(json_object(
            'path', json_extract(d.value, '$.path'),
            'read', CASE WHEN json_extract(d.value, '$.read') = 1
                AND EXISTS (SELECT 1 FROM json_each(PermissionPolicy.AllowedToolsJson) t WHERE t.value = 'ReadFile')
                THEN 'Allow' ELSE 'Deny' END,
            'write', CASE WHEN json_extract(d.value, '$.write') = 1
                AND EXISTS (SELECT 1 FROM json_each(PermissionPolicy.AllowedToolsJson) t WHERE t.value = 'WriteFile')
                THEN 'Ask' ELSE 'Deny' END,
            'delete', 'Deny'))
            FROM json_each(PermissionPolicy.DirectoriesJson) d)),
        'git', json_object('read', json('false'), 'stage', 'Deny', 'commit', 'Deny'),
        'shellProfiles', json('[]'),
        'mcpServers', json('[]'),
        'mode', 'BrokerOnly',
        'maxBackupBytesPerRun', 1073741824,
        'maxToolOutputBytes', 262144),
    -- Any binding or decision made under the old rules becomes stale.
    Version = Version + 1;

-- Statuses of spec 13 section 17: history is kept, only the names change.
UPDATE ToolInvocation SET State = CASE State
    WHEN 'Intent' THEN 'Pending'
    WHEN 'Started' THEN 'Running'
    WHEN 'Succeeded' THEN 'Completed'
    WHEN 'Unknown' THEN 'OutcomeUnknown'
    ELSE State END;

ALTER TABLE ToolInvocation ADD COLUMN ErrorCode TEXT NULL;
ALTER TABLE ToolInvocation ADD COLUMN Target TEXT NULL;
ALTER TABLE ToolInvocation ADD COLUMN BeforeVersion TEXT NULL;
ALTER TABLE ToolInvocation ADD COLUMN AfterVersion TEXT NULL;
ALTER TABLE ToolInvocation ADD COLUMN EffectJson TEXT NULL;
ALTER TABLE ToolInvocation ADD COLUMN BackupId TEXT NULL;
UPDATE ToolInvocation SET ErrorCode = 'OutcomeUnknown' WHERE State = 'OutcomeUnknown';
