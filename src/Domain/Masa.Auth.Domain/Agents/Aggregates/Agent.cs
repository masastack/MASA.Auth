// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Text.RegularExpressions;

namespace Masa.Auth.Domain.Agents.Aggregates;

/// <summary>
/// AI 小助手（Agent）一等身份聚合：独立于人类 User，负责主体身份、负责人归属、角色授权（复用 MASA RBAC Role）与绑定的 OAuth Client。
/// </summary>
public class Agent : FullAggregateRoot<Guid, Guid>
{
    private static readonly Regex CodePattern = new("^[a-z0-9][a-z0-9-]{0,62}$", RegexOptions.Compiled);

    public string Code { get; private set; } = "";

    public string Name { get; private set; } = "";

    public string Description { get; private set; } = "";

    public string Avatar { get; private set; } = "";

    public bool Enabled { get; private set; }

    public Guid OwnerId { get; private set; }

    public Guid? OwnerTeamId { get; private set; }

    /// <summary>
    /// 绑定的 OAuth Machine Client.ClientId（可空：允许只配置权限档案的 Agent）。
    /// 非空时全局唯一：一个 OAuth Client 凭据至多归属一个 Agent，确保换票时 client_id → agent_id 反查与 act.sub 归因唯一确定。
    /// </summary>
    public string? ClientId { get; private set; }

    /// <summary>角色授权（与人的 UserRole 同构）：明确声明该 Agent 允许调用哪些工具/API 权限。</summary>
    public List<AgentRole> Roles { get; private set; } = new();

    private Agent()
    {
    }

    public Agent(
        string code,
        string name,
        string description,
        string avatar,
        Guid ownerId,
        Guid? ownerTeamId,
        string? clientId)
    {
        Id = Guid.NewGuid();
        SetCode(code);
        SetBasicFields(name, description, avatar);
        if (ownerId == Guid.Empty) throw new ArgumentException("OwnerId is required.", nameof(ownerId));
        OwnerId = ownerId;
        OwnerTeamId = ownerTeamId == Guid.Empty ? null : ownerTeamId;
        ClientId = string.IsNullOrWhiteSpace(clientId) ? null : clientId.Trim();
        Enabled = true;
    }

    public static bool IsValidCode(string? code) => !string.IsNullOrWhiteSpace(code) && CodePattern.IsMatch(code);

    private void SetCode(string code)
    {
        if (!IsValidCode(code))
            throw new ArgumentException("Code must match ^[a-z0-9][a-z0-9-]{0,62}$.", nameof(code));
        Code = code;
    }

    private void SetBasicFields(string name, string description, string avatar)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Name is required.", nameof(name));
        var trimmedName = name.Trim();
        if (trimmedName.Length > 50) throw new ArgumentException("Name cannot exceed 50 characters.", nameof(name));
        Name = trimmedName;
        Description = description ?? "";
        Avatar = avatar ?? "";
    }

    public void Update(string name, string description, string avatar, Guid? ownerTeamId)
    {
        SetBasicFields(name, description, avatar);
        OwnerTeamId = ownerTeamId == Guid.Empty ? null : ownerTeamId;
    }

    public void Enable() => Enabled = true;

    public void Disable() => Enabled = false;

    public void TransferOwner(Guid newOwnerId)
    {
        if (newOwnerId == Guid.Empty) throw new ArgumentException("OwnerId is required.", nameof(newOwnerId));
        OwnerId = newOwnerId;
    }

    public void SetRoles(IEnumerable<Guid> roleIds)
    {
        var ids = roleIds.Where(id => id != Guid.Empty).Distinct().ToList();
        Roles.Clear();
        foreach (var roleId in ids)
        {
            Roles.Add(new AgentRole(Id, roleId));
        }
    }
}
