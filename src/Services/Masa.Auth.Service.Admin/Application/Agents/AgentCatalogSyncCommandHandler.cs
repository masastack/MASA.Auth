// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Service.Admin.Application.Permissions.Commands;

namespace Masa.Auth.Service.Admin.Application.Agents;

/// <summary>
/// Agent 目录 <c>GrantedScopes</c> 的权限/角色变更同步入口：统一用 <c>[EventHandler(100)]</c> 排在
/// 数据库写入 handler（<c>[EventHandler(1)]</c>）与 Redis 角色/权限缓存更新 handler（<c>[EventHandler(99)]</c>）之后执行，
/// 确保重算 <c>GrantedScopes</c> 时读到的角色权限缓存已是最新值，消除“先读旧缓存刷新目录”的竞态。
/// </summary>
public class AgentCatalogSyncCommandHandler
{
    readonly AgentCatalogSyncService _catalogSync;

    public AgentCatalogSyncCommandHandler(AgentCatalogSyncService catalogSync)
    {
        _catalogSync = catalogSync ?? throw new ArgumentNullException(nameof(catalogSync));
    }

    [EventHandler(100)]
    public async Task AddRoleAsync(AddRoleCommand command) =>
        await _catalogSync.RefreshByRolesSafeAsync(new[] { command.Result.Id });

    [EventHandler(100)]
    public async Task UpdateRoleAsync(UpdateRoleCommand command) =>
        await _catalogSync.RefreshByRolesSafeAsync(new[] { command.Role.Id });

    [EventHandler(100)]
    public async Task RemoveRoleAsync(RemoveRoleCommand command) =>
        await _catalogSync.RefreshByRolesSafeAsync(new[] { command.Role.Id });

    [EventHandler(100)]
    public async Task UpsertPermissionAsync(UpsertPermissionCommand command) =>
        await _catalogSync.RefreshByPermissionsSafeAsync(new[] { command.PermissionDetail.Id });

    [EventHandler(100)]
    public async Task RemovePermissionAsync(RemovePermissionCommand command) =>
        await _catalogSync.RefreshByPermissionsSafeAsync(new[] { command.PermissionId });
}
