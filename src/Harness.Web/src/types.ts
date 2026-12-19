// DTOs mirrored from Harness.App/Operations/Dto.cs and Core models. Keep in sync with the C# side.

export type TicketStatus = 'New' | 'Assigned' | 'InProgress' | 'Blocked' | 'Review' | 'Done' | 'Failed' | 'Cancelled';
export type RunStatus = 'Queued' | 'Running' | 'PauseRequested' | 'Paused' | 'Waiting' | 'RetryPending' | 'Cancelling'
  | 'Completed' | 'Failed' | 'Cancelled' | 'Interrupted';
export type Activity = 'Idle' | 'Running' | 'WaitingForParent' | 'WaitingForChildren' | 'Paused' | 'Disabled';
export type Availability = 'Available' | 'RateLimited' | 'NetworkUnavailable' | 'AuthRequired' | 'Unknown';
export type Detail = 'Brief' | 'Detailed' | 'Diagnostic';

export interface ModelSettings { reasoningEffort: string | null; thinking: string | null; maxOutputTokens: number | null; temperature: number | null }
export interface RunSettings { maxTurns: number; stepTimeoutSeconds: number; maxRetries: number }
export interface ContextSettings { contextLimitTokens: number | null; reserveForResponseTokens: number; compressionEnabled: boolean; keepRecentEntries: number }

export interface AgentStatusView {
  agentId: string; activity: Activity; activityText: string; availability: Availability; availabilityReason: string;
  availabilityCheckedAt: string | null; openTickets: number; lastActivityAt: string | null; stopReason: string | null; potentiallyActive: boolean;
}

export interface Agent {
  id: string; teamId: string; parentId: string | null; name: string; role: string; roleDescription: string; instructions: string;
  providerId: string; profileId: string | null; modelId: string; model: ModelSettings; run: RunSettings; context: ContextSettings;
  isEnabled: boolean; configVersion: number; x: number; y: number; status: AgentStatusView | null;
}

export interface Team { id: string; name: string; rootAgentId: string; version: number; agents: Agent[] }
export interface TeamSummary { id: string; name: string; rootAgentId: string; version: number }

export interface Ticket {
  id: string; teamId: string; parentTicketId: string | null; rootTicketId: string; origin: 'User' | 'Agent'; createdByAgentId: string | null;
  assignedToAgentId: string; title: string; description: string; acceptanceCriteria: string; priority: number; status: TicketStatus;
  createdAt: string; updatedAt: string; completedAt: string | null; version: number; assignmentEpoch: number; blockReason: string | null;
  retryOfTicketId: string | null; resultText: string | null; pendingAction: string | null;
}

export interface EventDto {
  sequence: number; id: string; teamId: string | null; agentId: string | null; ticketId: string | null; runId: string | null;
  correlationId: string; timestampUtc: string; type: string; severity: 'Info' | 'Warning' | 'Error'; detail: Detail; summary: string;
  safeDetailsJson: string; byUser: boolean;
}

export interface Message {
  id: string; ticketId: string; assignmentEpoch: number; senderKind: 'User' | 'Agent' | 'System'; senderAgentId: string | null;
  recipientKind: 'User' | 'Agent' | 'System'; recipientAgentId: string | null; kind: string; body: string; createdAt: string;
}

export interface Run {
  id: string; agentId: string; ticketId: string; assignmentEpoch: number; status: RunStatus; waitReason: string | null; configVersion: number;
  previousRunId: string | null; turns: number; createdAt: string; startedAt: string | null; finishedAt: string | null; lastProgressAt: string | null;
  nextAttemptAt: string | null; error: string | null; potentiallyActive: boolean; providerId: string; modelId: string;
}

export interface Failure {
  id: string; agentId: string; ticketId: string | null; runId: string | null; kind: string; occurredAt: string; evidence: string;
  lastProgressAt: string | null; retryAfter: string | null; recoveryOptions: string[];
}

export interface ModelCapability {
  id: string; displayName: string; reasoningEfforts: string[]; thinkingModes: string[]; supportsTemperature: boolean;
  supportsMaxOutputTokens: boolean; contextTokens: number | null; family: string;
}

export interface Capabilities {
  adapterVersion: string; toolVersion: string | null; checkedAt: string; structuredOutput: string; supportsCancel: boolean; supportsResume: boolean;
  fromVerifiedMatrix: boolean; models: ModelCapability[]; allowsCustomModel: boolean; notes: string; admissionBlocker: string | null;
}

export interface Profile {
  id: string; providerId: string; name: string; settings: Record<string, string>; hasSecret: boolean; maxConcurrency: number;
  isConfirmed: boolean; capabilities: Capabilities | null;
}

export interface Limits {
  globalConcurrency: number; defaultMaxRuns: number; defaultMaxTickets: number; defaultMaxRetries: number;
  defaultDeadlineMinutes: number; maxRetryBackoffSeconds: number;
}

export interface Budget { rootTicketId: string; maxRuns: number; maxTickets: number; maxRetries: number; deadline: string | null; usedRuns: number; usedTickets: number; usedRetries: number }

export interface TicketDetails {
  ticket: Ticket; messages: Message[]; children: Ticket[]; dependencies: { ticketId: string; dependsOnTicketId: string; isRequired: boolean }[];
  assignments: { ticketId: string; assignmentEpoch: number; oldAgentId: string | null; newAgentId: string; reason: string; initiator: string; handoffJson: string | null; at: string }[];
  runs: Run[]; failures: Failure[]; artifacts: { id: string; name: string; kind: string; version: number; sha256: string; ownerAgentId: string; createdAt: string; preview: string }[];
  budget: Budget | null;
}

export type Mode = 'designer' | 'work' | 'tickets' | 'schedules' | 'settings' | 'recovery';
