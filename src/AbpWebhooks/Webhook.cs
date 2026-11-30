using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using AbpLanguages;
using Volo.Abp.Domain.Entities;
using Volo.Abp.EntityFrameworkCore;

namespace AbpWebhooks;

/// <summary>
/// An outgoing webhook (0.9.0, docs/adr/0006-webhook-definitions.md): the events of a scope (a project, say) or of the
/// whole site (a null scope) sent to an outside address, signed with its secret, and read as a service account, so its
/// payloads hold only what that account may read.
/// </summary>
public class Webhook : Entity<Guid>
{
    protected Webhook()
    {
    }

    public Webhook(Guid id, Guid? scopeId, Guid createdBy) : base(id)
    {
        ScopeId = scopeId;
        CreatedBy = createdBy;
        CreatedAt = UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>Its name as written.</summary>
    public string Name { get; set; } = "";

    /// <summary>Its name in other languages, by language code; <see cref="Name"/> is the name as written.</summary>
    public Dictionary<string, string> Names { get; set; } = [];

    public string Url { get; set; } = "";

    /// <summary>The scope whose events it sends; null for the site's, every scope its service account may read.</summary>
    public Guid? ScopeId { get; private set; }

    public List<string> Events { get; set; } = [];

    /// <summary>The service account a payload is read as.</summary>
    public Guid ActAs { get; set; }

    /// <summary>The signing secret, protected with Data Protection (<see cref="WebhookDefinitionOptions.SecretPurpose"/>).</summary>
    public string ProtectedSecret { get; set; } = "";

    public bool Enabled { get; set; } = true;

    public Guid CreatedBy { get; private set; }

    public DateTime CreatedAt { get; private set; }

    public DateTime UpdatedAt { get; set; }

    /// <summary>Its name in the request's language: its own rendition when it has one, else as written.</summary>
    public string ShownName() => LanguageChain.Current.PickWritten(Name, Names);

    /// <summary>Its names for an editor: every rendition, and the source language's the name as written.</summary>
    public Dictionary<string, string> EditableNames() => new(Names) { [LanguageChain.Current.Source] = Name };
}

/// <summary>
/// The webhooks' table, in the application's own context, as for the delivery queue: the context implements this, maps it
/// with <see cref="WebhookDefinitionsModel.ConfigureWebhooks"/> and stands in for it
/// (<c>options.ReplaceDbContext&lt;IWebhookDefinitionsDbContext&gt;()</c>).
/// </summary>
public interface IWebhookDefinitionsDbContext : IEfCoreDbContext
{
    DbSet<Webhook> Webhooks { get; }
}

public static class WebhookDefinitionsModel
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Maps the webhooks: <paramref name="table"/> in <paramref name="schema"/> (the context's default when null), the scope
    /// in <paramref name="scopeColumn"/>, so a table made before keeps its own name for it (a project's, say).
    /// </summary>
    public static ModelBuilder ConfigureWebhooks(this ModelBuilder builder, string table = "webhooks", string? schema = null, string scopeColumn = "ScopeId")
    {
        builder.Entity<Webhook>(b =>
        {
            b.ToTable(table, schema);
            b.Property(x => x.Name).HasMaxLength(200).IsRequired();
            b.Property(x => x.Names).HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb").HasConversion(
                v => JsonSerializer.Serialize(v, Json),
                v => JsonSerializer.Deserialize<Dictionary<string, string>>(v, Json) ?? new(),
                new ValueComparer<Dictionary<string, string>>(
                    (a, b) => a!.Count == b!.Count && !a.Except(b).Any(),
                    v => v.Aggregate(0, (hash, pair) => HashCode.Combine(hash, pair.Key, pair.Value)),
                    v => new Dictionary<string, string>(v)));
            b.Property(x => x.Url).HasMaxLength(2000).IsRequired();
            b.Property(x => x.ScopeId).HasColumnName(scopeColumn);
            b.Property(x => x.ProtectedSecret).IsRequired();
            b.HasIndex(x => x.ScopeId);
        });
        return builder;
    }
}
