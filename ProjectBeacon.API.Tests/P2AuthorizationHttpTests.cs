namespace ProjectBeacon.API.Tests;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Domain.Entities.Identity;
using ProjectBeacon.Domain.Entities.Projects;
using ProjectBeacon.Domain.Enums;
using ProjectBeacon.Infrastructure.Data;

[Collection("api-http")]
public sealed class P2AuthorizationHttpTests
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    [Fact]
    public async Task MilestoneMutations_RequireProjectMembershipAndRespectProjectScopedRoutes()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Milestone mutation org" });
        var orgId = org.GetProperty("id").GetGuid();
        var projectA = await PostJson(client, "/v1/projects", new { name = "Milestone project A", orgId });
        var projectAId = projectA.GetProperty("id").GetGuid();
        var projectB = await PostJson(client, "/v1/projects", new { name = "Milestone project B", orgId });
        var projectBId = projectB.GetProperty("id").GetGuid();

        var milestone = await PostJson(
            client,
            $"/v1/projects/{projectAId}/milestones",
            new
            {
                name = "Scoped milestone",
                description = "Must not be changed through another project path.",
                projectId = projectAId,
                order = 1
            });
        var milestoneId = milestone.GetProperty("id").GetGuid();

        var outsiderJwt = await RegisterAndLogin(
            client, "milestone-outsider", "milestone-outsider@beacon.local");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", outsiderJwt);

        var createDenied = await client.PostAsJsonAsync(
            $"/v1/projects/{projectAId}/milestones",
            new
            {
                name = "Unauthorized milestone",
                description = (string?)null,
                projectId = projectAId,
                order = 2
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, createDenied.StatusCode);

        var listDenied = await client.GetAsync(
            $"/v1/projects/{projectAId}/milestones",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, listDenied.StatusCode);

        var getDenied = await client.GetAsync(
            $"/v1/projects/{projectAId}/milestones/{milestoneId}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, getDenied.StatusCode);

        var legacyGetDenied = await client.GetAsync(
            $"/v1/milestones/{milestoneId}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, legacyGetDenied.StatusCode);

        var updateBody = new
        {
            milestoneId,
            name = "Tampered milestone",
            description = "Unauthorized update",
            order = 2,
            expectedRevision = 1
        };
        var wrongProjectUpdate = await client.PutAsJsonAsync(
            $"/v1/projects/{projectBId}/milestones/{milestoneId}",
            updateBody,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, wrongProjectUpdate.StatusCode);

        var updateDenied = await client.PutAsJsonAsync(
            $"/v1/projects/{projectAId}/milestones/{milestoneId}",
            updateBody,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, updateDenied.StatusCode);

        var closeDenied = await client.PostAsync(
            $"/v1/projects/{projectAId}/milestones/{milestoneId}/close",
            content: null,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, closeDenied.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);
        var closed = await client.PostAsync(
            $"/v1/projects/{projectAId}/milestones/{milestoneId}/close",
            content: null,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, closed.StatusCode);

        var wrongProjectReopen = await client.PostAsync(
            $"/v1/projects/{projectBId}/milestones/{milestoneId}/reopen",
            content: null,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, wrongProjectReopen.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", outsiderJwt);
        var reopenDenied = await client.PostAsync(
            $"/v1/projects/{projectAId}/milestones/{milestoneId}/reopen",
            content: null,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, reopenDenied.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);
        var wrongProjectDelete = await client.DeleteAsync(
            $"/v1/projects/{projectBId}/milestones/{milestoneId}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, wrongProjectDelete.StatusCode);

        var wrongProjectGet = await client.GetAsync(
            $"/v1/projects/{projectBId}/milestones/{milestoneId}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, wrongProjectGet.StatusCode);

        var stillExists = await client.GetAsync(
            $"/v1/projects/{projectAId}/milestones/{milestoneId}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, stillExists.StatusCode);
        var listAllowed = await client.GetAsync(
            $"/v1/projects/{projectAId}/milestones",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, listAllowed.StatusCode);
        var savedMilestone = await stillExists.Content.ReadFromJsonAsync<JsonElement>(Json, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Scoped milestone", savedMilestone.GetProperty("name").GetString());
        Assert.Equal(2, savedMilestone.GetProperty("revision").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, savedMilestone.GetProperty("closedAt").ValueKind);
    }

    [Fact]
    public async Task AddMember_NonMember_Returns403()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "P", orgId });
        var projectId = project.GetProperty("id").GetGuid();

        var outsiderJwt = await RegisterAndLogin(client, "outsider1", "o1@beacon.local");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", outsiderJwt);

        var me = await client.GetFromJsonAsync<JsonElement>("/v1/auth/me", TestContext.Current.CancellationToken);
        var outsiderId = me.GetProperty("id").GetGuid();

        var response = await client.PostAsJsonAsync($"/v1/projects/{projectId}/members", new
        {
            projectId,
            userId = outsiderId,
            role = 1
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task AddMember_ProjectOwner_Succeeds()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "P", orgId });
        var projectId = project.GetProperty("id").GetGuid();

        var outsiderJwt = await RegisterAndLogin(client, "outsider2", "o2@beacon.local");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", outsiderJwt);
        var me = await client.GetFromJsonAsync<JsonElement>("/v1/auth/me", TestContext.Current.CancellationToken);
        var outsiderId = me.GetProperty("id").GetGuid();

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);
        var response = await client.PostAsJsonAsync($"/v1/projects/{projectId}/members", new
        {
            projectId,
            userId = outsiderId,
            role = 1
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RemoveMember_NonMember_CannotRemoveOther_Returns403()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "P", orgId });
        var projectId = project.GetProperty("id").GetGuid();

        var outsiderJwt = await RegisterAndLogin(client, "outsider3", "o3@beacon.local");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", outsiderJwt);
        var me = await client.GetFromJsonAsync<JsonElement>("/v1/auth/me", TestContext.Current.CancellationToken);
        var outsiderId = me.GetProperty("id").GetGuid();

        var adminMe = new AuthenticationHeaderValue("Bearer", adminJwt);
        client.DefaultRequestHeaders.Authorization = adminMe;
        var adminInfo = await client.GetFromJsonAsync<JsonElement>("/v1/auth/me", TestContext.Current.CancellationToken);
        var adminId = adminInfo.GetProperty("id").GetGuid();

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", outsiderJwt);
        var response = await client.DeleteAsync($"/v1/projects/{projectId}/members/{adminId}", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task RemoveMember_SelfRemoval_Succeeds()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "P", orgId });
        var projectId = project.GetProperty("id").GetGuid();

        var outsiderJwt = await RegisterAndLogin(client, "outsider4", "o4@beacon.local");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", outsiderJwt);
        var me = await client.GetFromJsonAsync<JsonElement>("/v1/auth/me", TestContext.Current.CancellationToken);
        var outsiderId = me.GetProperty("id").GetGuid();

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);
        await PostJson(client, $"/v1/projects/{projectId}/members", new
        {
            projectId,
            userId = outsiderId,
            role = 1
        });

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", outsiderJwt);
        var response = await client.DeleteAsync($"/v1/projects/{projectId}/members/{outsiderId}", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task CreateToken_NonMember_Returns403()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "P", orgId });
        var projectId = project.GetProperty("id").GetGuid();

        var outsiderJwt = await RegisterAndLogin(client, "outsider5", "o5@beacon.local");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", outsiderJwt);

        var response = await client.PostAsJsonAsync($"/v1/projects/{projectId}/tokens", new
        {
            projectId,
            name = "hacker-token",
            capabilities = 1
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task CreateToken_ProjectOwner_Succeeds()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "P", orgId });
        var projectId = project.GetProperty("id").GetGuid();

        var response = await client.PostAsJsonAsync($"/v1/projects/{projectId}/tokens", new
        {
            projectId,
            name = "legit-token",
            capabilities = 1
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RevokeToken_NonMember_Returns403()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "P", orgId });
        var projectId = project.GetProperty("id").GetGuid();

        var token = await PostJson(client, $"/v1/projects/{projectId}/tokens", new
        {
            projectId,
            name = "to-revoke",
            capabilities = 1
        });
        var tokenId = token.GetProperty("id").GetGuid();

        var outsiderJwt = await RegisterAndLogin(client, "outsider6", "o6@beacon.local");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", outsiderJwt);

        var response = await client.DeleteAsync($"/v1/projects/{projectId}/tokens/{tokenId}", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task RevokeToken_ProjectOwner_Succeeds()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "P", orgId });
        var projectId = project.GetProperty("id").GetGuid();

        var token = await PostJson(client, $"/v1/projects/{projectId}/tokens", new
        {
            projectId,
            name = "to-revoke-ok",
            capabilities = 1
        });
        var tokenId = token.GetProperty("id").GetGuid();

        var response = await client.DeleteAsync($"/v1/projects/{projectId}/tokens/{tokenId}", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task ApiToken_CannotCreateTokens_Returns403()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "P", orgId });
        var projectId = project.GetProperty("id").GetGuid();

        var tokenResponse = await PostJson(client, $"/v1/projects/{projectId}/tokens", new
        {
            projectId,
            name = "api-token",
            capabilities = 1
        });
        var apiTokenValue = tokenResponse.GetProperty("token").GetString()!;

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiTokenValue);
        var response = await client.PostAsJsonAsync($"/v1/projects/{projectId}/tokens", new
        {
            projectId,
            name = "escalated",
            capabilities = 1
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ApiToken_CannotAddMembers_Returns403()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "P", orgId });
        var projectId = project.GetProperty("id").GetGuid();

        var tokenResponse = await PostJson(client, $"/v1/projects/{projectId}/tokens", new
        {
            projectId,
            name = "api-token-m",
            capabilities = 1
        });
        var apiTokenValue = tokenResponse.GetProperty("token").GetString()!;

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiTokenValue);
        var outsiderId = Guid.NewGuid();
        var response = await client.PostAsJsonAsync($"/v1/projects/{projectId}/members", new
        {
            projectId,
            userId = outsiderId,
            role = 1
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task UpdateProject_NonMember_Returns403()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "P", orgId });
        var projectId = project.GetProperty("id").GetGuid();

        var outsiderJwt = await RegisterAndLogin(client, "outsider7", "o7@beacon.local");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", outsiderJwt);

        var response = await client.PutAsJsonAsync($"/v1/projects/{projectId}", new
        {
            projectId,
            name = "Hacked"
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task UpdateProject_SystemAdmin_Succeeds()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "P", orgId });
        var projectId = project.GetProperty("id").GetGuid();

        var response = await client.PutAsJsonAsync($"/v1/projects/{projectId}", new
        {
            projectId,
            name = "Renamed"
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ApiToken_CannotUpdateProject_Returns403()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "P", orgId });
        var projectId = project.GetProperty("id").GetGuid();

        var tokenResponse = await PostJson(client, $"/v1/projects/{projectId}/tokens", new
        {
            projectId,
            name = "api-token-upd",
            capabilities = 1
        });
        var apiTokenValue = tokenResponse.GetProperty("token").GetString()!;

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiTokenValue);
        var response = await client.PutAsJsonAsync($"/v1/projects/{projectId}", new
        {
            projectId,
            name = "TokenHacked"
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task GetToken_NonMember_Returns403()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "P", orgId });
        var projectId = project.GetProperty("id").GetGuid();

        var token = await PostJson(client, $"/v1/projects/{projectId}/tokens", new
        {
            projectId,
            name = "secret-token",
            capabilities = 1
        });
        var tokenId = token.GetProperty("id").GetGuid();

        var outsiderJwt = await RegisterAndLogin(client, "outsider8", "o8@beacon.local");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", outsiderJwt);

        var response = await client.GetAsync($"/v1/projects/{projectId}/tokens/{tokenId}", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ApiToken_CannotListTokens_Returns403()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "P", orgId });
        var projectId = project.GetProperty("id").GetGuid();

        var tokenResponse = await PostJson(client, $"/v1/projects/{projectId}/tokens", new
        {
            projectId,
            name = "api-token-l",
            capabilities = 1
        });
        var apiTokenValue = tokenResponse.GetProperty("token").GetString()!;

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiTokenValue);
        var response = await client.GetAsync($"/v1/projects/{projectId}/tokens", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task GetToken_CrossProject_Returns404()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var projectA = await PostJson(client, "/v1/projects", new { name = "A", orgId });
        var projectIdA = projectA.GetProperty("id").GetGuid();
        var projectB = await PostJson(client, "/v1/projects", new { name = "B", orgId });
        var projectIdB = projectB.GetProperty("id").GetGuid();

        var token = await PostJson(client, $"/v1/projects/{projectIdA}/tokens", new
        {
            projectIdA,
            name = "in-a",
            capabilities = 1
        });
        var tokenId = token.GetProperty("id").GetGuid();

        var response = await client.GetAsync($"/v1/projects/{projectIdB}/tokens/{tokenId}", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task GetProject_OrgMemberWithoutProjectMembership_IsForbidden()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Read Scope Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "Private Project", orgId });
        var projectId = project.GetProperty("id").GetGuid();

        var memberJwt = await RegisterAndLogin(client, "org-only-reader", "org-only-reader@beacon.local");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", memberJwt);
        var me = await client.GetFromJsonAsync<JsonElement>("/v1/auth/me", TestContext.Current.CancellationToken);
        var memberId = me.GetProperty("id").GetGuid();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BeaconDbContext>();
            using (TenantScope.EnterUnscoped())
            {
                db.OrgMembers.Add(OrgMember.Create(orgId, memberId, MemberRole.Member));
                await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            }
        }

        var response = await client.GetAsync(
            $"/v1/projects/{projectId}",
            TestContext.Current.CancellationToken);

        // Tenant filtering hides a project from a same-org member without explicit membership.
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task GetProject_ProjectMemberCanReadMetadataButNotTrustedReviewCommand()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Project Read Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "Member Project", orgId });
        var projectId = project.GetProperty("id").GetGuid();

        var update = await client.PutAsJsonAsync($"/v1/projects/{projectId}", new
        {
            projectId,
            name = "Member Project",
            description = "Visible metadata",
            reviewCheckCommand = "dotnet test --dangerous-shell-option",
            expectedRevision = project.GetProperty("revision").GetInt32()
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(update.IsSuccessStatusCode,
            await update.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var adminResponse = await client.GetAsync(
            $"/v1/projects/{projectId}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, adminResponse.StatusCode);
        var adminBody = await adminResponse.Content.ReadFromJsonAsync<JsonElement>(
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("dotnet test --dangerous-shell-option",
            adminBody.GetProperty("reviewCheckCommand").GetString());

        var memberJwt = await RegisterAndLogin(client, "project-reader", "project-reader@beacon.local");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", memberJwt);
        var me = await client.GetFromJsonAsync<JsonElement>("/v1/auth/me", TestContext.Current.CancellationToken);
        var memberId = me.GetProperty("id").GetGuid();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BeaconDbContext>();
            using (TenantScope.EnterUnscoped())
            {
                db.ProjectMembers.Add(ProjectMember.Create(projectId, memberId, MemberRole.Member));
                await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            }
        }

        var response = await client.GetAsync(
            $"/v1/projects/{projectId}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Member Project", body.GetProperty("name").GetString());
        Assert.Null(body.GetProperty("reviewCheckCommand").GetString());

        var projectListResponse = await client.GetAsync("/v1/projects", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, projectListResponse.StatusCode);
        var projectList = await projectListResponse.Content.ReadFromJsonAsync<JsonElement>(
            cancellationToken: TestContext.Current.CancellationToken);
        var listedProject = Assert.Single(
            projectList.EnumerateArray(), item => item.GetProperty("id").GetGuid() == projectId);
        Assert.Null(listedProject.GetProperty("reviewCheckCommand").GetString());
    }

    [Fact]
    public async Task ListProjects_OrgMemberSeesOnlyExplicitProjectMemberships()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Project Listing Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var projectA = await PostJson(client, "/v1/projects", new { name = "Assigned", orgId });
        var projectB = await PostJson(client, "/v1/projects", new { name = "Not Assigned", orgId });
        var projectAId = projectA.GetProperty("id").GetGuid();
        var projectBId = projectB.GetProperty("id").GetGuid();

        var memberJwt = await RegisterAndLogin(client, "org-project-reader", "org-project-reader@beacon.local");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", memberJwt);
        var me = await client.GetFromJsonAsync<JsonElement>("/v1/auth/me", TestContext.Current.CancellationToken);
        var memberId = me.GetProperty("id").GetGuid();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BeaconDbContext>();
            using (TenantScope.EnterUnscoped())
            {
                db.OrgMembers.Add(OrgMember.Create(orgId, memberId, MemberRole.Member));
                db.ProjectMembers.Add(ProjectMember.Create(projectAId, memberId, MemberRole.Member));
                await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            }
        }

        var response = await client.GetAsync(
            $"/v1/orgs/{orgId}/projects",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var projects = await response.Content.ReadFromJsonAsync<JsonElement>(
            cancellationToken: TestContext.Current.CancellationToken);
        var ids = projects.EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).ToArray();
        Assert.Contains(projectAId, ids);
        Assert.DoesNotContain(projectBId, ids);
    }

    [Fact]
    public async Task GetOrg_NonMember_IsForbiddenAndListOrgsReturnsOnlyMemberships()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var first = await PostJson(client, "/v1/orgs", new { name = "Visible Org" });
        var firstId = first.GetProperty("id").GetGuid();
        var second = await PostJson(client, "/v1/orgs", new { name = "Hidden Org" });
        var secondId = second.GetProperty("id").GetGuid();

        var memberJwt = await RegisterAndLogin(client, "single-org-reader", "single-org-reader@beacon.local");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", memberJwt);
        var me = await client.GetFromJsonAsync<JsonElement>("/v1/auth/me", TestContext.Current.CancellationToken);
        var memberId = me.GetProperty("id").GetGuid();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BeaconDbContext>();
            using (TenantScope.EnterUnscoped())
            {
                db.OrgMembers.Add(OrgMember.Create(firstId, memberId, MemberRole.Member));
                await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            }
        }

        var visible = await client.GetAsync("/v1/orgs", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, visible.StatusCode);
        var orgs = await visible.Content.ReadFromJsonAsync<JsonElement>(
            cancellationToken: TestContext.Current.CancellationToken);
        var ids = orgs.EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).ToArray();
        Assert.Contains(firstId, ids);
        Assert.DoesNotContain(secondId, ids);

        var hidden = await client.GetAsync($"/v1/orgs/{secondId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, hidden.StatusCode);
    }

    [Fact]
    public async Task ModelRoleBinding_NonAdminHuman_IsForbiddenByHttpRoute()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Model Binding Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "Model Binding Project", orgId });
        var projectId = project.GetProperty("id").GetGuid();
        var outsiderJwt = await RegisterAndLogin(client, "model-outsider-http", "model-outsider-http@beacon.local");

        // Tenant scope is selected for the request, but the actor has no project membership.
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", outsiderJwt);
        client.DefaultRequestHeaders.Remove("X-Project-Id");
        client.DefaultRequestHeaders.Add("X-Project-Id", projectId.ToString("D"));

        var response = await client.PostAsJsonAsync("/v1/models/bind", new
        {
            role = "Actor",
            modelBackendId = Guid.NewGuid()
        }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ApiToken_TaskCapabilities_CannotReadOrAdministerModelRegistryOrProxy()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Model API Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "Model API Project", orgId });
        var projectId = project.GetProperty("id").GetGuid();
        var token = await PostJson(client, $"/v1/projects/{projectId}/tokens", new
        {
            projectId,
            name = "task-capability-model-deny",
            capabilities = (int)(Domain.Enums.ApiTokenCapability.TaskRead | Domain.Enums.ApiTokenCapability.TaskWrite)
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", token.GetProperty("token").GetString());

        var registry = await client.GetAsync("/v1/models", TestContext.Current.CancellationToken);
        var proxyStatus = await client.GetAsync("/v1/models/proxy/status", TestContext.Current.CancellationToken);
        var reload = await client.PostAsync("/v1/models/proxy/reload", content: null,
            cancellationToken: TestContext.Current.CancellationToken);
        var unload = await client.PostAsync("/v1/models/proxy/unload", content: null,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, registry.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, proxyStatus.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, reload.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, unload.StatusCode);
    }

    [Fact]
    public async Task ApiToken_WithReadCapabilities_CanReadLabelsAndContextNodes_ButNotProjectMetadata()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Read API Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "Read API Project", orgId });
        var projectId = project.GetProperty("id").GetGuid();

        // TaskRead grants explicitly exposed label reads; ContextRead grants context reads.
        // Neither capability grants project metadata.
        var token = await PostJson(client, $"/v1/projects/{projectId}/tokens", new
        {
            projectId,
            name = "agent-read-only",
            capabilities = 1 | 8
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", token.GetProperty("token").GetString());

        var projectResponse = await client.GetAsync($"/v1/projects/{projectId}", TestContext.Current.CancellationToken);
        var labelsResponse = await client.GetAsync($"/v1/projects/{projectId}/labels", TestContext.Current.CancellationToken);
        var nodesResponse = await client.GetAsync($"/v1/projects/{projectId}/context/nodes", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, projectResponse.StatusCode);
        Assert.True(labelsResponse.StatusCode == HttpStatusCode.OK,
            $"Label read returned {(int)labelsResponse.StatusCode}: {await labelsResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)}");
        Assert.True(nodesResponse.StatusCode == HttpStatusCode.OK,
            $"Context-node read returned {(int)nodesResponse.StatusCode}: {await nodesResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)}");

        var draftWrite = await client.PostAsJsonAsync(
            $"/v1/projects/{projectId}/context/drafts", new { },
            cancellationToken: TestContext.Current.CancellationToken);
        var constraintProposal = await client.PostAsJsonAsync(
            $"/v1/projects/{projectId}/constraints/propose", new { },
            cancellationToken: TestContext.Current.CancellationToken);
        var decisionProposal = await client.PostAsJsonAsync(
            $"/v1/projects/{projectId}/decisions/propose", new { },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, draftWrite.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, constraintProposal.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, decisionProposal.StatusCode);
    }

    [Fact]
    public async Task ProposalMine_HumanActor_Returns403()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var projectId = Guid.NewGuid();
        var response = await client.GetAsync(
            $"/v1/projects/{projectId}/proposals/mine",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ProposalInbox_NonMember_Returns403()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Proposal Access Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "Proposal Access Project", orgId });
        var projectId = project.GetProperty("id").GetGuid();

        var outsiderJwt = await RegisterAndLogin(client, "proposal-outsider", "proposal-outsider@beacon.local");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", outsiderJwt);
        client.DefaultRequestHeaders.Remove("X-Project-Id");
        client.DefaultRequestHeaders.Add("X-Project-Id", projectId.ToString("D"));

        var response = await client.GetAsync(
            $"/v1/projects/{projectId}/proposals",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ProposalInbox_ProjectOwner_Returns200()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Proposal Owner Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "Proposal Owner Project", orgId });
        var projectId = project.GetProperty("id").GetGuid();
        client.DefaultRequestHeaders.Remove("X-Project-Id");
        client.DefaultRequestHeaders.Add("X-Project-Id", projectId.ToString("D"));

        var response = await client.GetAsync(
            $"/v1/projects/{projectId}/proposals",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task CreateMilestoneProposal_OmitsTargetIdAndUsesIdempotentAcceptance()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Milestone proposal org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "Milestone proposal project", orgId });
        var projectId = project.GetProperty("id").GetGuid();
        client.DefaultRequestHeaders.Add("X-Project-Id", projectId.ToString("D"));

        var request = new
        {
            targetKind = "Milestone",
            operation = "Create",
            baseRevision = 0,
            payload = new
            {
                name = "Alpha checkpoint",
                description = "First reviewed roadmap milestone.",
                order = 1
            },
            rationaleMarkdown = "Introduces the first roadmap checkpoint.",
            idempotencyKey = "milestone-create-http-" + Guid.NewGuid().ToString("N")
        };

        var created = await client.PostAsJsonAsync(
            $"/v1/projects/{projectId}/proposals", request,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var proposal = await created.Content.ReadFromJsonAsync<JsonElement>(Json, cancellationToken: TestContext.Current.CancellationToken);
        var proposalId = proposal.GetProperty("id").GetGuid();
        var milestoneId = proposal.GetProperty("targetId").GetGuid();
        Assert.NotEqual(Guid.Empty, milestoneId);
        Assert.Equal("Create", proposal.GetProperty("operation").GetString());
        Assert.Equal(0, proposal.GetProperty("baseRevision").GetInt32());
        Assert.Equal("Pending", proposal.GetProperty("status").GetString());

        var duplicate = await client.PostAsJsonAsync(
            $"/v1/projects/{projectId}/proposals", request,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, duplicate.StatusCode);
        var duplicateProposal = await duplicate.Content.ReadFromJsonAsync<JsonElement>(Json, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(proposalId, duplicateProposal.GetProperty("id").GetGuid());
        Assert.Equal(milestoneId, duplicateProposal.GetProperty("targetId").GetGuid());

        var accepted = await client.PostAsJsonAsync(
            $"/v1/projects/{projectId}/proposals/{proposalId}/accept",
            new { },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var acceptedProposal = await accepted.Content.ReadFromJsonAsync<JsonElement>(Json, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Accepted", acceptedProposal.GetProperty("status").GetString());
        Assert.Equal(1, acceptedProposal.GetProperty("appliedRevision").GetInt32());

        var milestonesResponse = await client.GetAsync(
            $"/v1/projects/{projectId}/milestones",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, milestonesResponse.StatusCode);
        var milestones = await milestonesResponse.Content.ReadFromJsonAsync<JsonElement>(Json, cancellationToken: TestContext.Current.CancellationToken);
        var milestone = Assert.Single(milestones.EnumerateArray());
        Assert.Equal(milestoneId, milestone.GetProperty("id").GetGuid());
        Assert.Equal("Alpha checkpoint", milestone.GetProperty("name").GetString());
        Assert.Equal("First reviewed roadmap milestone.", milestone.GetProperty("description").GetString());
        Assert.Equal(1, milestone.GetProperty("revision").GetInt32());
    }

    [Fact]
    public async Task AcceptProposal_InvalidAcceptedPayload_Returns400WithoutApplyingProposal()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var adminJwt = await BootstrapAndLogin(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var org = await PostJson(client, "/v1/orgs", new { name = "Proposal Payload Org" });
        var orgId = org.GetProperty("id").GetGuid();
        var project = await PostJson(client, "/v1/projects", new { name = "Proposal Payload Project", orgId });
        var projectId = project.GetProperty("id").GetGuid();
        client.DefaultRequestHeaders.Add("X-Project-Id", projectId.ToString("D"));

        var created = await client.PostAsJsonAsync(
            $"/v1/projects/{projectId}/proposals",
            new
            {
                targetKind = "ProjectDescription",
                targetId = projectId,
                operation = "Update",
                baseRevision = 1,
                payload = new { description = "Proposed description" },
                rationaleMarkdown = "Clarifies the project purpose.",
                idempotencyKey = "invalid-accepted-payload-http-test"
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var proposal = await created.Content.ReadFromJsonAsync<JsonElement>(Json, cancellationToken: TestContext.Current.CancellationToken);
        var proposalId = proposal.GetProperty("id").GetGuid();

        var invalid = await client.PostAsJsonAsync(
            $"/v1/projects/{projectId}/proposals/{proposalId}/accept",
            new { acceptedPayload = new[] { "not", "an", "object" } },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var projectResponse = await client.GetAsync(
            $"/v1/projects/{projectId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, projectResponse.StatusCode);
        var projectJson = await projectResponse.Content.ReadFromJsonAsync<JsonElement>(Json, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotEqual("Proposed description", projectJson.GetProperty("description").GetString());

        var inbox = await client.GetAsync(
            $"/v1/projects/{projectId}/proposals", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, inbox.StatusCode);
        var proposals = await inbox.Content.ReadFromJsonAsync<JsonElement>(Json, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Pending", proposals[0].GetProperty("status").GetString());
    }

    private static async Task<string> BootstrapAndLogin(HttpClient client)
    {
        var bootRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/auth/bootstrap");
        bootRequest.Content = JsonContent.Create(new { });
        bootRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AuthApiFactory.BootstrapToken);
        var boot = await client.SendAsync(bootRequest);
        boot.EnsureSuccessStatusCode();
        var bootJson = await boot.Content.ReadFromJsonAsync<JsonElement>(Json);
        var password = bootJson.GetProperty("password").GetString();
        var login = await client.PostAsJsonAsync("/v1/auth/login", new { login = "admin", password });
        login.EnsureSuccessStatusCode();
        var loginJson = await login.Content.ReadFromJsonAsync<JsonElement>(Json);
        return loginJson.GetProperty("token").GetString()!;
    }

    private static async Task<string> RegisterAndLogin(HttpClient client, string login, string email)
    {
        var oldAuth = client.DefaultRequestHeaders.Authorization?.ToString();
        client.DefaultRequestHeaders.Authorization = null;
        try
        {
            var register = await client.PostAsJsonAsync("/v1/auth/register", new
            {
                login,
                email,
                password = "Passw0rd!x"
            });
            Assert.True(register.IsSuccessStatusCode, await register.Content.ReadAsStringAsync());
            var loginResponse = await client.PostAsJsonAsync("/v1/auth/login", new { login, password = "Passw0rd!x" });
            Assert.True(loginResponse.IsSuccessStatusCode, await loginResponse.Content.ReadAsStringAsync());
            var loginJson = await loginResponse.Content.ReadFromJsonAsync<JsonElement>(Json);
            return loginJson.GetProperty("token").GetString()!;
        }
        finally
        {
            if (oldAuth is not null)
                client.DefaultRequestHeaders.Authorization = System.Net.Http.Headers.AuthenticationHeaderValue.Parse(oldAuth);
        }
    }

    private static async Task<JsonElement> PostJson(HttpClient client, string url, object body)
    {
        var response = await client.PostAsJsonAsync(url, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{url} {response.StatusCode} {text}");
        return JsonSerializer.Deserialize<JsonElement>(text, Json);
    }
}
