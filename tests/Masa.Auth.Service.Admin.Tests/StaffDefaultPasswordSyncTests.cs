// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Contracts.Admin;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Contracts.Admin.Infrastructure.Phone;
using Masa.Auth.Contracts.Admin.Subjects;
using Masa.Auth.Service.Admin.Application.Subjects;
using Masa.Auth.Service.Admin.Application.Subjects.Commands;
using Masa.BuildingBlocks.Caching;
using Masa.BuildingBlocks.Dispatcher.Events;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Masa.Auth.Service.Admin.Tests;

/// <summary>
/// 人员同步创建账号前必须已配置员工默认密码，不能再有硬编码兜底。
/// </summary>
public class StaffDefaultPasswordSyncTests
{
    [Fact]
    public async Task SyncStaff_WithoutConfiguredDefaultPassword_ThrowsUserFriendlyError()
    {
        var handler = new StaffCommandHandler(
            null!,
            null!,
            StubProxy.Create<IDistributedCacheClient>(),
            NullLogger<CommandHandler>.Instance,
            StubProxy.Create<IEventBus>(),
            new PhoneHelper(null!),
            null!,
            null!,
            null!,
            null!,
            null!,
            null!);
        var command = new SyncStaffCommand(new List<SyncStaffDto>
        {
            new()
            {
                DisplayName = "张三",
                JobNumber = "A001",
                PhoneNumber = "13800000001"
            }
        });

        var exception = await Assert.ThrowsAsync<UserFriendlyException>(() => handler.SyncStaffAsync(command));

        Assert.Equal(UserFriendlyExceptionCodes.STAFF_DEFAULT_PASSWORD_NOT_CONFIGURED, exception.ErrorCode);
    }
}
