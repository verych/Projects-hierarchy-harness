using System.Security.Cryptography;
using System.Text;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Tickets;

namespace Harness.Core.Commands;

/// <summary>
/// Explicit artifact hand-over along one edge. Knowing an artifact Id or path gives no access:
/// only a grant to the recipient does. Private files never become artifacts automatically.
/// </summary>
internal sealed class ArtifactCommands(Mailbox mail)
{
    public const int MaxArtifactChars = 200_000;

    public object ReadArtifact(IDataSession s, RunContext ctx, Payload p)
    {
        var id = p.Id("artifactId");
        p.NoOtherFields();
        var a = s.Tools.GetArtifact(id);
        if (a is null || (a.OwnerAgentId != ctx.Agent.Id && !s.Tools.HasGrant(a.Id, ctx.Agent.Id)))
            throw HarnessException.Denied("Нет доступа к этому артефакту.");
        return new { artifactId = a.Id, a.Name, a.Kind, a.Version, sha256 = a.Sha256, content = a.Content };
    }

    /// <summary>recipient: "manager" (creator of the run ticket) or "assignee" of a ticket the agent created.</summary>
    public object ShareArtifact(IDataSession s, RunContext ctx, Ticket runTicket, Payload p)
    {
        var recipient = p.Enum("recipient", "manager", "assignee");
        var name = p.Str("name", 200);
        var content = p.Str("content", MaxArtifactChars);
        var targetTicketId = p.OptId("ticketId");
        p.NoOtherFields();

        Ticket ticket;
        Guid recipientId;
        if (recipient == "manager")
        {
            if (runTicket.Origin == TicketOrigin.User)
                throw HarnessException.Invalid("Корень передаёт результат пользователю через SubmitReport.");
            ticket = runTicket;
            recipientId = runTicket.CreatedByAgentId!.Value;
        }
        else
        {
            ticket = targetTicketId is { } tid ? s.Tickets.Get(tid) ?? throw HarnessException.Denied("Нет доступа к тикету.") : runTicket;
            if (TicketAccess.RoleOf(ctx.Agent.Id, ticket) != TicketRole.Creator)
                throw HarnessException.Denied("Передать артефакт исполнителю можно только по тикету, который вы поставили.");
            if (ticket.ParentTicketId != runTicket.Id)
                throw HarnessException.Denied("Передать артефакт можно только по подзадаче текущей задачи.");
            recipientId = ticket.AssignedToAgentId;
        }

        var previous = s.Tools.ListArtifactsByTicket(ticket.Id).Where(a => a.OwnerAgentId == ctx.Agent.Id && a.Name == name).ToList();
        var artifact = new Artifact
        {
            Id = Guid.NewGuid(), TeamId = ticket.TeamId, OwnerAgentId = ctx.Agent.Id, TicketId = ticket.Id, Name = name,
            Content = content, Sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))),
            Version = previous.Count == 0 ? 1 : previous.Max(a => a.Version) + 1, CreatedAt = s.Now,
        };
        s.Tools.InsertArtifact(artifact);
        s.Tools.InsertGrant(new ArtifactGrant(artifact.Id, recipientId, ticket.Id, $"ShareArtifact -> {recipient}", ctx.Agent.Id, s.Now));
        // The recipient learns about the hand-over by a message: a subordinate waiting for this material is woken by it,
        // otherwise both sides wait for each other. The manager is not woken: the report that follows does that.
        var note = $"Передан артефакт \"{name}\" (версия {artifact.Version}), artifactId={artifact.Id}. Прочитай его командой ReadArtifact.";
        if (recipient == "manager")
            mail.ToCreator(s, ticket, PartyKind.Agent, ctx.Agent.Id, MessageKind.Info, note, wake: false);
        else
            mail.ToAssignee(s, ticket, PartyKind.Agent, ctx.Agent.Id, MessageKind.Info, note);
        return new { artifactId = artifact.Id, artifact.Version, artifact.Sha256 };
    }
}
