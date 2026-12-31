// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Service.Admin.Mcp.Models;

public class McpPagedResult<T> where T : class
{
    public long Total { get; set; }

    public int Page { get; set; }

    public int PageSize { get; set; }

    public List<T> Items { get; set; } = new();
}
