// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Domain.Organizations.Aggregates;
using Masa.Auth.Domain.Subjects.Aggregates;
using Masa.Auth.EntityFrameworkCore;
using Masa.Auth.Service.Admin.Application.Subjects;
using Masa.Auth.Service.Admin.Application.Subjects.Queries;
using Masa.BuildingBlocks.StackSdks.Auth.Contracts.Enum;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Masa.Auth.Service.Admin.Tests;

/// <summary>
/// StaffQueryHandler 按部门取人员 / 统计人数：口径为「该部门及其全部子部门」，同一人员只算一次，
/// 且「统计人数」与「实际取到的人员」必须一致（消息任务的预计人数与实际发送范围同源）。
/// 真实的 StaffQueryHandler + SQLite 内存库，部门树：
/// <code>
/// Root ─┬─ A ─┬─ A1
///       │     └─ A2
///       └─ B ──── B1
/// </code>
/// </summary>
public class StaffQueryHandlerDepartmentTests : IDisposable
{
    readonly SqliteAuthDb _db = new();
    int _seq;

    AuthDbContext Context => _db.Context;

    public void Dispose() => _db.Dispose();

    //按部门取人员 / 统计人数只用到 AuthDbContext
    StaffQueryHandler NewHandler() => new(Context, null!, null!, null!);

    sealed record Org(
        Department Root, Department A, Department A1, Department A2, Department B, Department B1,
        Staff InRoot, Staff InA, Staff InA1, Staff InA2, Staff InB, Staff InB1, Staff InA1AndA2)
    {
        public IEnumerable<Department> Departments => new[] { Root, A, A1, A2, B, B1 };
    }

    async Task<Department> AddDepartmentAsync(string name, Department? parent = null)
    {
        var department = new Department(name, "", parent, true);
        Context.Set<Department>().Add(department);
        await Context.SaveChangesAsync();
        return department;
    }

    async Task<Staff> AddStaffAsync()
    {
        var n = ++_seq;
        var account = $"staff{n}";
        var phoneNumber = $"1380000{n:D4}";
        var email = $"{account}@x.com";
        var user = new User(account, account, null, account, "", "", email, phoneNumber,
            new Staff(account, account + "-staff", "", "", "", GenderTypes.Male, phoneNumber, email, $"J{n}", null, StaffTypes.Internal, true));
        Context.Set<User>().Add(user);
        await Context.SaveChangesAsync();
        return user.Staff!;
    }

    //部门的直属成员；同一人员可以放进多个部门（DepartmentStaff 是多对多）
    async Task AssignAsync(Department department, params Staff[] staffs)
    {
        department.SetStaffs(staffs.Select(staff => staff.Id).ToArray());
        await Context.SaveChangesAsync();
    }

    async Task<Org> SeedAsync()
    {
        var root = await AddDepartmentAsync("Root");
        var a = await AddDepartmentAsync("A", root);
        var a1 = await AddDepartmentAsync("A1", a);
        var a2 = await AddDepartmentAsync("A2", a);
        var b = await AddDepartmentAsync("B", root);
        var b1 = await AddDepartmentAsync("B1", b);

        var inRoot = await AddStaffAsync();
        var inA = await AddStaffAsync();
        var inA1 = await AddStaffAsync();
        var inA2 = await AddStaffAsync();
        var inB = await AddStaffAsync();
        var inB1 = await AddStaffAsync();
        var inA1AndA2 = await AddStaffAsync();

        await AssignAsync(root, inRoot);
        await AssignAsync(a, inA);
        await AssignAsync(a1, inA1, inA1AndA2);
        await AssignAsync(a2, inA2, inA1AndA2);
        await AssignAsync(b, inB);
        await AssignAsync(b1, inB1);

        //让被测的查询从数据库读取，而不是命中种子数据阶段的身份映射
        Context.ChangeTracker.Clear();
        return new Org(root, a, a1, a2, b, b1, inRoot, inA, inA1, inA2, inB, inB1, inA1AndA2);
    }

    async Task<int> CountAsync(Guid departmentId)
    {
        var query = new StaffTotalByDepartmentQuery(departmentId);
        await NewHandler().GetStaffTotalByDepartmentAsync(query);
        return query.Result;
    }

    async Task<List<Guid>> StaffIdsAsync(Guid departmentId)
    {
        var query = new StaffsByDepartmentQuery(departmentId);
        await NewHandler().GetStaffsByDepartmentAsync(query);
        return query.Result.Select(staff => staff.Id).ToList();
    }

    static IEnumerable<Guid> Sorted(IEnumerable<Guid> ids) => ids.OrderBy(id => id);

    async Task SoftDeleteAsync(Department department)
    {
        //与生产的软删除结果一致：IsDeleted 置位（生产的全局查询过滤器此时会隐藏它，被测代码也自己排除已删除部门）
        var tracked = await Context.Set<Department>().SingleAsync(d => d.Id == department.Id);
        Context.Entry(tracked).Property(nameof(Department.IsDeleted)).CurrentValue = true;
        await Context.SaveChangesAsync();
        Context.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Count_IncludesAllDescendants_AndCountsEachStaffOnce()
    {
        var org = await SeedAsync();

        Assert.Equal(7, await CountAsync(org.Root.Id)); //根部门本身没有的人也算：全公司
        Assert.Equal(4, await CountAsync(org.A.Id)); //A + A1 + A2；同属 A1 与 A2 的人只算一次
        Assert.Equal(2, await CountAsync(org.A1.Id));
        Assert.Equal(2, await CountAsync(org.A2.Id));
        Assert.Equal(2, await CountAsync(org.B.Id)); //B + B1
        Assert.Equal(1, await CountAsync(org.B1.Id)); //叶子部门保持直属成员口径
    }

    [Fact]
    public async Task Staffs_IncludesAllDescendants_AndReturnsEachStaffOnce()
    {
        var org = await SeedAsync();

        var inA = await StaffIdsAsync(org.A.Id);

        Assert.Equal(
            Sorted(new[] { org.InA.Id, org.InA1.Id, org.InA2.Id, org.InA1AndA2.Id }),
            Sorted(inA));
        Assert.Equal(inA.Count, inA.Distinct().Count());
        Assert.Equal(7, (await StaffIdsAsync(org.Root.Id)).Count);
    }

    [Fact]
    public async Task Count_AlwaysMatchesStaffs_ForEveryDepartment()
    {
        var org = await SeedAsync();

        //预计人数（统计）与实际发送范围（取人员）必须同源，否则就会出现「显示 0 人却发出了消息」的口径错位
        foreach (var department in org.Departments)
        {
            Assert.Equal((await StaffIdsAsync(department.Id)).Count, await CountAsync(department.Id));
        }
    }

    [Fact]
    public async Task UnknownOrEmptyDepartment_YieldsNobody()
    {
        await SeedAsync();

        Assert.Equal(0, await CountAsync(Guid.NewGuid()));
        Assert.Empty(await StaffIdsAsync(Guid.NewGuid()));

        //Guid.Empty 恰好是根部门的 ParentId，不能因此被展开成「全公司」
        Assert.Equal(0, await CountAsync(Guid.Empty));
        Assert.Empty(await StaffIdsAsync(Guid.Empty));
    }

    [Fact]
    public async Task DeletedDepartment_IsExcluded_AndSoIsEverythingBelowIt()
    {
        var org = await SeedAsync();

        await SoftDeleteAsync(org.A2);

        //A2 已删除：只属于 A2 的人不再计入；同时属于 A1 的人仍通过 A1 计入
        Assert.Equal(3, await CountAsync(org.A.Id));
        Assert.Equal(0, await CountAsync(org.A2.Id));

        await SoftDeleteAsync(org.B);

        //B 已删除：B 与其下属部门 B1 都不在部门树里了，不再计入
        Assert.Equal(0, await CountAsync(org.B.Id));
        Assert.Equal(4, await CountAsync(org.Root.Id)); //7 - InA2（只属于已删除的 A2）- InB - InB1；InA1AndA2 仍通过 A1 计入
        Assert.Equal((await StaffIdsAsync(org.Root.Id)).Count, await CountAsync(org.Root.Id));
    }

    [Fact]
    public async Task ParentCycle_Terminates()
    {
        var org = await SeedAsync();

        //异常数据：A 的上级被改成它的子部门 A1，A 与 A1 互为上下级且脱离了根
        var a = await Context.Set<Department>().SingleAsync(d => d.Id == org.A.Id);
        a.Move(await Context.Set<Department>().SingleAsync(d => d.Id == org.A1.Id));
        await Context.SaveChangesAsync();
        Context.ChangeTracker.Clear();

        Assert.Equal(4, await CountAsync(org.A.Id)); //A、A1、A2 各自成员，去重
        Assert.Equal(4, await CountAsync(org.A1.Id)); //经 A 可达 A2
    }
}
