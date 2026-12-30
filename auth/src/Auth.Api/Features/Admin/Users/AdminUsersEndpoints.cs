using Auth.Api.Features.Admin.Users.BanUser;
using Auth.Api.Features.Admin.Users.GetUser;
using Auth.Api.Features.Admin.Users.ListUsers;
using Auth.Api.Features.Admin.Users.UnbanUser;

namespace Auth.Api.Features.Admin.Users;

/// <summary>The admin user API (contracts/openapi/admin-users.yaml, E17.2). The gateway (E17.3) maps /api/admin/users… to these paths by removing /api.</summary>
public static class AdminUsersEndpoints
{
    public static IEndpointRouteBuilder MapAdminUsers(this IEndpointRouteBuilder routes) =>
        routes.MapListUsers().MapGetUser().MapBanUser().MapUnbanUser();
}
