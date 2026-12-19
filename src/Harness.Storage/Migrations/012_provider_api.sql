-- 012: the OpenAI-compatible HTTP provider is called "api" instead of "qwen": it talks to any such server
-- (LiteLLM, vLLM, Ollama...), Qwen is only one of the models behind it. Everything that keys on the provider
-- id moves; logs, messages and history keep the old word as they were written.
UPDATE Agent SET ProviderId = 'api' WHERE ProviderId = 'qwen';
UPDATE ProviderProfile SET ProviderId = 'api' WHERE ProviderId = 'qwen';
UPDATE AgentSession SET ProviderId = 'api' WHERE ProviderId = 'qwen';
UPDATE ToolModeEvidence SET ProviderId = 'api' WHERE ProviderId = 'qwen';
UPDATE AgentAvailabilitySnapshot SET ProviderKey = 'api' || substr(ProviderKey, 5) WHERE ProviderKey LIKE 'qwen:%';
-- Run snapshots carry the provider of the run: a retry of an old run must find the provider under its new id.
UPDATE AgentRun SET ConfigSnapshotJson = replace(ConfigSnapshotJson, '"providerId":"qwen"', '"providerId":"api"')
WHERE ConfigSnapshotJson LIKE '%"providerId":"qwen"%';
