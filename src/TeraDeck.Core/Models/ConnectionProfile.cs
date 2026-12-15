using System.Text.Json.Serialization;

namespace TeraDeck.Core.Models;

/// <summary>统一的连接配置信封：强类型核心字段 + per-Kind 选项（见 §4.1）。</summary>
public sealed record ConnectionProfile
{
    public required string Id { get; init; }

    /// <summary>稳定字符串 id：<c>ssh</c> / <c>local.shell</c> / <c>wsl</c> / <c>telnet</c> / <c>db.mysql</c> / <c>db.sqlite</c> ...</summary>
    public required string Kind { get; init; }

    public required string Name { get; init; }

    public string? GroupId { get; init; }

    public string? ProxyId { get; init; }

    public string? TunnelId { get; init; }

    /// <summary>可复用凭据引用（密码/密钥不进入 profile）。</summary>
    public string? IdentityId { get; init; }

    public ConnectionOptions Options { get; init; } = new NoneOptions();
}

/// <summary>per-Kind 选项基类；具体类型用 System.Text.Json 源生成多态序列化。</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "$kind", UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization)]
public abstract record ConnectionOptions;

public sealed record NoneOptions : ConnectionOptions;
