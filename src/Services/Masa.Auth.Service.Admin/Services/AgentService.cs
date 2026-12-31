// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Contracts.Admin.Infrastructure.Constants;

namespace Masa.Auth.Service.Admin.Services;

/// <summary>
/// Agent 维护模块 API。DisableAutoMapRoute=true 下显式 Map*，写端点标方法级 [MasaAuthorize]（登录 + 权限码）；
/// 列表/详情不单独维护查看权限码，仅标 [Authorize] 要求登录（页面入口由 agent 菜单权限控制，同 User/Role 读接口），
/// 不能省略特性（无 IAuthorizeData 元数据时不会进入 DefaultPolicy，会直接匿名放行）。
/// 内部 SSO 查询走共享 Redis 目录，不经本控制器。
/// </summary>
public class AgentService : ServiceBase
{
    public AgentService() : base("api/agent")
    {
#pragma warning disable CS0618 // DisableAutoMapRoute=true 项目显式禁用自动路由映射，必须显式 Map*（同 OnlineUserService）
        MapGet(ListAsync, "list");
        MapGet(GetDetailAsync, "detail");
        MapPost(CreateAsync, "create");
        MapPut(UpdateAsync, "{id}");
        MapPut(TransferOwnerAsync, "{id}/owner");
        MapPost(EnableAsync, "{id}/enable");
        MapPost(DisableAsync, "{id}/disable");
        MapPost(RevokeTokensAsync, "{id}/revoke");
        MapDelete(RemoveAsync, "{id}");
        MapPut(UpdateRolesAsync, "{id}/roles");
#pragma warning restore CS0618
    }

    [Authorize]
    public async Task<PaginationDto<AgentListItemDto>> ListAsync(
        [FromServices] IEventBus eventBus, GetAgentPaginationDto input)
    {
        var query = new AgentPaginationQuery(input);
        await eventBus.PublishAsync(query);
        return query.Result;
    }

    [Authorize]
    public async Task<AgentDetailDto> GetDetailAsync(
        [FromServices] IEventBus eventBus, [FromQuery] Guid id)
    {
        var query = new AgentDetailQuery(id);
        await eventBus.PublishAsync(query);
        return query.Result;
    }

    [MasaAuthorize(ElementPermissionCodes.ApiAgentCreate)]
    public async Task<CreateAgentResultDto> CreateAsync(
        [FromServices] IEventBus eventBus,
        [FromServices] OperaterProvider operaterProvider,
        [FromServices] IUserContext userContext,
        [FromServices] ILogger<AgentService> logger,
        [FromBody] CreateAgentDto dto)
    {
        var command = new CreateAgentCommand(dto);
        await eventBus.PublishAsync(command);
        await WriteAuditAsync(eventBus, operaterProvider, userContext, logger, OperationTypes.AddClient,
            $"创建Agent：{command.Result.Agent.Name}({command.Result.Agent.Code})，ClientId={command.Result.Agent.ClientId}");
        return command.Result;
    }

    [MasaAuthorize(ElementPermissionCodes.ApiAgentUpdate)]
    public async Task UpdateAsync(
        [FromServices] IEventBus eventBus,
        [FromServices] OperaterProvider operaterProvider,
        [FromServices] IUserContext userContext,
        [FromServices] ILogger<AgentService> logger,
        Guid id, [FromBody] UpdateAgentDto dto)
    {
        await eventBus.PublishAsync(new UpdateAgentCommand(id, dto));
        await WriteAuditAsync(eventBus, operaterProvider, userContext, logger, OperationTypes.EditClient,
            $"修改Agent资料：AgentId={id}，Name={dto.Name}");
    }

    [MasaAuthorize(ElementPermissionCodes.ApiAgentTransferOwner)]
    public async Task TransferOwnerAsync(
        [FromServices] IEventBus eventBus,
        [FromServices] OperaterProvider operaterProvider,
        [FromServices] IUserContext userContext,
        [FromServices] ILogger<AgentService> logger,
        Guid id, [FromQuery] Guid newOwnerId)
    {
        await eventBus.PublishAsync(new TransferAgentOwnerCommand(id, newOwnerId));
        await WriteAuditAsync(eventBus, operaterProvider, userContext, logger, OperationTypes.EditClient,
            $"转移Agent负责人：AgentId={id}，NewOwnerId={newOwnerId}");
    }

    [MasaAuthorize(ElementPermissionCodes.ApiAgentControl)]
    public async Task EnableAsync(
        [FromServices] IEventBus eventBus,
        [FromServices] OperaterProvider operaterProvider,
        [FromServices] IUserContext userContext,
        [FromServices] ILogger<AgentService> logger,
        Guid id)
    {
        await eventBus.PublishAsync(new SetAgentEnabledCommand(id, true));
        await WriteAuditAsync(eventBus, operaterProvider, userContext, logger, OperationTypes.EditClient,
            $"启用Agent：AgentId={id}");
    }

    [MasaAuthorize(ElementPermissionCodes.ApiAgentControl)]
    public async Task DisableAsync(
        [FromServices] IEventBus eventBus,
        [FromServices] OperaterProvider operaterProvider,
        [FromServices] IUserContext userContext,
        [FromServices] ILogger<AgentService> logger,
        Guid id)
    {
        await eventBus.PublishAsync(new SetAgentEnabledCommand(id, false));
        await WriteAuditAsync(eventBus, operaterProvider, userContext, logger, OperationTypes.EditClient,
            $"停用Agent：AgentId={id}");
    }

    [MasaAuthorize(ElementPermissionCodes.ApiAgentControl)]
    public async Task<IResult> RevokeTokensAsync(
        [FromServices] IEventBus eventBus,
        [FromServices] OperaterProvider operaterProvider,
        [FromServices] IUserContext userContext,
        [FromServices] ILogger<AgentService> logger,
        Guid id)
    {
        var command = new RevokeAgentTokensCommand(id);
        await eventBus.PublishAsync(command);
        await WriteAuditAsync(eventBus, operaterProvider, userContext, logger, OperationTypes.SignOut,
            $"手动吊销Agent令牌：AgentId={id}，删除授权数={command.RemovedGrantCount}");
        return Results.Ok(new { command.RemovedGrantCount });
    }

    [MasaAuthorize(ElementPermissionCodes.ApiAgentControl)]
    public async Task RemoveAsync(
        [FromServices] IEventBus eventBus,
        [FromServices] OperaterProvider operaterProvider,
        [FromServices] IUserContext userContext,
        [FromServices] ILogger<AgentService> logger,
        Guid id)
    {
        await eventBus.PublishAsync(new RemoveAgentCommand(id));
        await WriteAuditAsync(eventBus, operaterProvider, userContext, logger, OperationTypes.RemoveClient,
            $"删除Agent：AgentId={id}");
    }

    [MasaAuthorize(ElementPermissionCodes.ApiAgentRole)]
    public async Task UpdateRolesAsync(
        [FromServices] IEventBus eventBus,
        [FromServices] OperaterProvider operaterProvider,
        [FromServices] IUserContext userContext,
        [FromServices] ILogger<AgentService> logger,
        Guid id, [FromBody] List<Guid> roleIds)
    {
        await eventBus.PublishAsync(new UpdateAgentRolesCommand(id, roleIds));
        await WriteAuditAsync(eventBus, operaterProvider, userContext, logger, OperationTypes.EditUserAuthorization,
            $"修改Agent角色：AgentId={id}，RoleIds={string.Join(',', roleIds ?? new List<Guid>())}");
    }

    static async Task WriteAuditAsync(
        IEventBus eventBus, OperaterProvider operaterProvider, IUserContext userContext, ILogger logger,
        OperationTypes type, string description)
    {
        // best-effort：主操作已生效，审计写入失败只记日志不阻断接口
        try
        {
            var operatorId = userContext.GetUserId<Guid>();
            if (operatorId == Guid.Empty) return;
            var operatorName = (await operaterProvider.GetUserAsync(operatorId))?.RealDisplayName;
            await eventBus.PublishAsync(new AddOperationLogCommand(
                operatorId,
                string.IsNullOrEmpty(operatorName) ? operatorId.ToString() : operatorName,
                type, DateTime.UtcNow, description, null));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to write Agent audit log: {Description}", description);
        }
    }
}
