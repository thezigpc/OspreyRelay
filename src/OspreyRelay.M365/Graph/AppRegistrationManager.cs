using Microsoft.Graph;
using Microsoft.Graph.Applications.Item.AddPassword;
using Microsoft.Graph.Models;
using Microsoft.Graph.Models.ODataErrors;
using OspreyRelay.Core.Logging;

namespace OspreyRelay.M365.Graph;

public class AppRegistrationManager
{
    // Tag applied to every registration we create so we can find them again
    private const string RelayTag = "OspreyRelay365";

    private const string GraphAppId = "00000003-0000-0000-c000-000000000000";

    // The Microsoft Graph application permissions the relay needs. Their IDs are looked up by
    // name from the tenant's own Microsoft Graph service principal at run time — a hard-coded
    // ID with a single wrong character is rejected by Graph with "Permission being assigned
    // was not found on application", which is exactly how this used to fail.
    private static readonly string[] RelayPermissionNames =
    {
        "Mail.Send", "Mail.ReadWrite", "Files.ReadWrite.All", "Sites.ReadWrite.All"
    };

    /// <summary>Microsoft Graph as it exists in this tenant, with the relay's permissions resolved.</summary>
    private sealed record GraphPermissions(
        string ServicePrincipalId,
        IReadOnlyDictionary<string, Guid> RelayRoles,   // permission name → app role ID
        IReadOnlySet<Guid> AllAppRoleIds);              // every application permission Graph defines

    private readonly GraphServiceClient _adminClient;
    private readonly RelayLogger _logger;

    public AppRegistrationManager(GraphServiceClient adminClient, RelayLogger logger)
    {
        _adminClient = adminClient;
        _logger = logger;
    }

    public async Task<List<AppRegistrationInfo>> SearchExistingAsync(CancellationToken ct = default)
    {
        _logger.Info("Searching for existing OspreyRelay365 app registrations…");
        var results = new List<AppRegistrationInfo>();

        // Primary: filter by tag
        try
        {
            var page = await _adminClient.Applications.GetAsync(req =>
            {
                req.QueryParameters.Filter = $"tags/any(t:t eq '{RelayTag}')";
                req.QueryParameters.Select =
                    new[] { "id", "appId", "displayName", "createdDateTime", "passwordCredentials" };
            }, ct);

            if (page?.Value is { Count: > 0 } apps)
            {
                foreach (var a in apps)
                    results.Add(await MapAsync(a, ct));

                _logger.Success($"Found {results.Count} registration(s) via tag.");
                return results;
            }
        }
        catch (Exception ex)
        {
            _logger.Warning($"Tag filter unsupported, falling back to name search ({ex.Message})");
        }

        // Fallback: display name prefix
        try
        {
            var page = await _adminClient.Applications.GetAsync(req =>
            {
                req.QueryParameters.Filter = $"startswith(displayName,'{RelayTag}')";
                req.QueryParameters.Select =
                    new[] { "id", "appId", "displayName", "createdDateTime", "passwordCredentials" };
            }, ct);

            if (page?.Value != null)
                foreach (var a in page.Value)
                    results.Add(await MapAsync(a, ct));
        }
        catch (Exception ex)
        {
            _logger.Warning($"Name search failed: {ex.Message}");
        }

        _logger.Info($"Found {results.Count} registration(s).");
        return results;
    }

    public async Task<AppRegistrationInfo> CreateAsync(string displayName, CancellationToken ct = default)
    {
        _logger.Info($"Creating app registration '{displayName}'…");

        // Resolve the permission IDs first, so nothing is created if they cannot be found.
        var graph = await GetGraphPermissionsAsync(ct);

        var app = new Application
        {
            DisplayName = displayName,
            Tags = new List<string> { RelayTag },
            SignInAudience = "AzureADMyOrg",
            RequiredResourceAccess = new List<RequiredResourceAccess> { BuildRelayResourceAccess(graph) }
        };

        var created = await _adminClient.Applications.PostAsync(app, cancellationToken: ct)
            ?? throw new InvalidOperationException("App registration creation returned null.");

        _logger.Success($"App registered — client ID: {created.AppId}");

        // Create service principal so we can grant consent
        _logger.Info("Creating service principal…");
        var sp = await _adminClient.ServicePrincipals.PostAsync(
            new ServicePrincipal { AppId = created.AppId }, cancellationToken: ct)
            ?? throw new InvalidOperationException("Service principal creation returned null.");

        _logger.Success("Service principal created.");
        await GrantAdminConsentAsync(sp.Id!, graph, ct);

        var secret = await GenerateSecretAsync(created.Id!, displayName, ct);

        return new AppRegistrationInfo
        {
            ObjectId = created.Id!,
            AppId = created.AppId!,
            DisplayName = created.DisplayName!,
            ServicePrincipalId = sp.Id!,
            CreatedDateTime = created.CreatedDateTime?.DateTime,
            SecretExpiry = secret.expiry,
            ClientSecret = secret.value
        };
    }

    public async Task<AppRegistrationInfo> RegenerateSecretAsync(
        AppRegistrationInfo info, CancellationToken ct = default)
    {
        _logger.Info($"Regenerating client secret for '{info.DisplayName}'…");
        var secret = await GenerateSecretAsync(info.ObjectId, info.DisplayName, ct);
        return new AppRegistrationInfo
        {
            ObjectId = info.ObjectId,
            AppId = info.AppId,
            DisplayName = info.DisplayName,
            ServicePrincipalId = info.ServicePrincipalId,
            CreatedDateTime = info.CreatedDateTime,
            SecretExpiry = secret.expiry,
            ClientSecret = secret.value
        };
    }

    public async Task DeleteAsync(string objectId, CancellationToken ct = default)
    {
        _logger.Info("Deleting app registration…");
        await _adminClient.Applications[objectId].DeleteAsync(cancellationToken: ct);
        _logger.Success("App registration deleted.");
    }

    // ── private helpers ─────────────────────────────────────────────────────

    private async Task GrantAdminConsentAsync(string spId, GraphPermissions graph, CancellationToken ct)
    {
        _logger.Info($"Granting admin consent for {string.Join(", ", RelayPermissionNames)}…");

        foreach (var name in RelayPermissionNames)
            await AssignRoleAsync(spId, graph.ServicePrincipalId, graph.RelayRoles[name], name, ct);

        _logger.Success("Admin consent granted.");
    }

    /// <summary>
    /// Assigns one Graph app role. A service principal created moments ago is often not
    /// yet visible to the replica that handles this call, so "not found" is retried.
    /// </summary>
    private async Task AssignRoleAsync(
        string spId, string graphSpId, Guid roleId, string permissionName, CancellationToken ct)
    {
        const int maxAttempts = 8;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await _adminClient.ServicePrincipals[spId].AppRoleAssignments.PostAsync(
                    new AppRoleAssignment
                    {
                        PrincipalId = Guid.Parse(spId),
                        ResourceId  = Guid.Parse(graphSpId),
                        AppRoleId   = roleId
                    }, cancellationToken: ct);
                return;
            }
            catch (ODataError ex) when (IsNotYetReplicated(ex) && attempt < maxAttempts)
            {
                _logger.Info($"Service principal not visible yet — retrying in 5s ({attempt}/{maxAttempts - 1})…");
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
            catch (ODataError ex) when (ex.ResponseStatusCode == 403)
            {
                throw new InvalidOperationException(
                    $"Microsoft 365 refused to grant {permissionName} (403 {Describe(ex)}).\n\n" +
                    "Check that:\n" +
                    "  • the signed-in account is a Global Administrator or Privileged Role Administrator\n" +
                    "  • the Setup App has the delegated permissions Application.ReadWrite.All and " +
                    "AppRoleAssignment.ReadWrite.All, with admin consent granted", ex);
            }
            catch (ODataError ex)
            {
                throw new InvalidOperationException(
                    $"Granting {permissionName} failed ({ex.ResponseStatusCode} {Describe(ex)}).", ex);
            }
        }
    }

    // Only "the object you just created is not visible yet" is worth retrying. A permission ID
    // that Graph does not recognise is also a 400/404, but waiting will never fix that.
    private static bool IsNotYetReplicated(ODataError ex)
    {
        var message = ex.Error?.Message ?? "";
        if (message.Contains("Permission being assigned", StringComparison.OrdinalIgnoreCase)) return false;

        return ex.ResponseStatusCode == 404 ||
               (ex.ResponseStatusCode == 400 &&
                message.Contains("does not exist", StringComparison.OrdinalIgnoreCase));
    }

    private static string Describe(ODataError ex) =>
        $"{ex.Error?.Code}: {ex.Error?.Message ?? ex.Message}";

    /// <summary>
    /// Brings an existing relay registration up to date: grants any of the relay's permissions
    /// that are missing, and repairs the permission list shown on the app registration.
    /// Already-granted permissions are skipped.
    /// </summary>
    /// <param name="appObjectId">Object ID of the app registration; when given, its requested-permissions list is repaired too.</param>
    public async Task UpdatePermissionsAsync(
        string appSpId, string? appObjectId = null, CancellationToken ct = default)
    {
        _logger.Info("Checking existing permissions…");
        var graph = await GetGraphPermissionsAsync(ct);

        var existing = await _adminClient.ServicePrincipals[appSpId].AppRoleAssignments
            .GetAsync(cancellationToken: ct);
        var granted = existing?.Value?
            .Where(r => r.AppRoleId.HasValue)
            .Select(r => r.AppRoleId!.Value)
            .ToHashSet() ?? new HashSet<Guid>();

        var missing = RelayPermissionNames.Where(n => !granted.Contains(graph.RelayRoles[n])).ToList();

        if (missing.Count == 0)
        {
            _logger.Success("All required permissions are already granted.");
        }
        else
        {
            _logger.Info($"Adding {missing.Count} missing permission(s): {string.Join(", ", missing)}");
            foreach (var name in missing)
            {
                await AssignRoleAsync(appSpId, graph.ServicePrincipalId, graph.RelayRoles[name], name, ct);
                _logger.Success($"Granted: {name}");
            }
        }

        if (!string.IsNullOrWhiteSpace(appObjectId))
            await RepairRequestedPermissionsAsync(appObjectId, graph, ct);

        _logger.Success("Permission update complete.");
    }

    /// <summary>
    /// Makes the app registration's "API permissions" list match what the relay needs: adds any
    /// of the relay's permissions that are not listed and removes Graph application-permission
    /// entries whose ID Graph does not define (left behind by releases up to v0.2.1).
    /// Entries for other APIs and delegated permissions are kept as they are. The grants above
    /// are what the relay actually runs on, so a failure here is reported but not fatal.
    /// </summary>
    private async Task RepairRequestedPermissionsAsync(
        string appObjectId, GraphPermissions graph, CancellationToken ct)
    {
        try
        {
            var app = await _adminClient.Applications[appObjectId].GetAsync(req =>
                req.QueryParameters.Select = new[] { "id", "requiredResourceAccess" }, ct);

            var current      = app?.RequiredResourceAccess ?? new List<RequiredResourceAccess>();
            var otherApis    = current.Where(r => r.ResourceAppId != GraphAppId).ToList();
            var graphEntries = current.Where(r => r.ResourceAppId == GraphAppId)
                                      .SelectMany(r => r.ResourceAccess ?? new List<ResourceAccess>())
                                      .ToList();

            var kept = graphEntries
                .Where(a => a.Id.HasValue && (a.Type != "Role" || graph.AllAppRoleIds.Contains(a.Id.Value)))
                .ToList();
            var keptRoleIds = kept.Where(a => a.Type == "Role").Select(a => a.Id!.Value).ToHashSet();
            var toAdd = RelayPermissionNames
                .Select(n => graph.RelayRoles[n])
                .Where(id => !keptRoleIds.Contains(id))
                .ToList();

            int removed = graphEntries.Count - kept.Count;
            if (removed == 0 && toAdd.Count == 0) return;

            kept.AddRange(toAdd.Select(id => new ResourceAccess { Id = id, Type = "Role" }));
            otherApis.Add(new RequiredResourceAccess { ResourceAppId = GraphAppId, ResourceAccess = kept });

            await _adminClient.Applications[appObjectId].PatchAsync(
                new Application { RequiredResourceAccess = otherApis }, cancellationToken: ct);

            _logger.Info($"App registration permission list repaired ({toAdd.Count} added, {removed} invalid removed).");
        }
        catch (Exception ex)
        {
            var detail = ex is ODataError odata ? Describe(odata) : ex.Message;
            _logger.Warning("Permissions are granted, but the list on the app registration could not be tidied: " + detail);
        }
    }

    private static RequiredResourceAccess BuildRelayResourceAccess(GraphPermissions graph) => new()
    {
        ResourceAppId  = GraphAppId,
        ResourceAccess = RelayPermissionNames
            .Select(n => new ResourceAccess { Id = graph.RelayRoles[n], Type = "Role" })
            .ToList()
    };

    /// <summary>
    /// Reads Microsoft Graph's service principal in this tenant and resolves the relay's
    /// permission names to the app role IDs Graph itself publishes.
    /// </summary>
    private async Task<GraphPermissions> GetGraphPermissionsAsync(CancellationToken ct)
    {
        var graphSps = await _adminClient.ServicePrincipals.GetAsync(req =>
        {
            req.QueryParameters.Filter = $"appId eq '{GraphAppId}'";
            req.QueryParameters.Select = new[] { "id", "appRoles" };
        }, ct);

        var graphSp = graphSps?.Value?.FirstOrDefault();
        if (graphSp?.Id == null)
            throw new InvalidOperationException(
                "Could not locate the Microsoft Graph service principal in this tenant.");

        // Application permissions only: the same name can also exist as a delegated permission.
        var appRoles = (graphSp.AppRoles ?? new List<AppRole>())
            .Where(r => r.Id.HasValue
                        && r.IsEnabled != false
                        && (r.AllowedMemberTypes?.Contains("Application") ?? false))
            .ToList();

        var relayRoles = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in RelayPermissionNames)
        {
            var role = appRoles.FirstOrDefault(r => string.Equals(r.Value, name, StringComparison.OrdinalIgnoreCase));
            if (role != null) relayRoles[name] = role.Id!.Value;
        }

        var unresolved = RelayPermissionNames.Where(n => !relayRoles.ContainsKey(n)).ToList();
        if (unresolved.Count > 0)
            throw new InvalidOperationException(
                "Microsoft Graph in this tenant does not offer the application permission(s): " +
                string.Join(", ", unresolved) + ". Nothing was changed.");

        return new GraphPermissions(
            graphSp.Id, relayRoles, appRoles.Select(r => r.Id!.Value).ToHashSet());
    }

    private async Task<(string value, DateTime? expiry)> GenerateSecretAsync(
        string appObjectId, string hint, CancellationToken ct)
    {
        PasswordCredential cred;
        try
        {
            cred = await _adminClient.Applications[appObjectId].AddPassword.PostAsync(
                new AddPasswordPostRequestBody
                {
                    PasswordCredential = new PasswordCredential
                    {
                        DisplayName = $"OspreyRelay365-{DateTime.UtcNow:yyyyMMdd}",
                        EndDateTime = DateTimeOffset.UtcNow.AddYears(2)
                    }
                }, cancellationToken: ct) ?? throw new InvalidOperationException("Secret generation returned null.");
        }
        catch (ODataError ex)
        {
            // Tenants can block or limit client secrets through an Entra app management policy.
            throw new InvalidOperationException(
                $"Creating the client secret failed ({ex.ResponseStatusCode} {Describe(ex)}).\n\n" +
                "If this mentions a policy, the tenant restricts client secrets (Entra admin center → " +
                "Enterprise apps → Application policies). Allow secrets, or exempt this app, then use 'Regen Secret'.", ex);
        }

        _logger.Success($"Client secret created (expires {cred.EndDateTime:yyyy-MM-dd})");
        return (cred.SecretText!, cred.EndDateTime?.DateTime);
    }

    private async Task<AppRegistrationInfo> MapAsync(Application app, CancellationToken ct)
    {
        string spId = "";
        try
        {
            var sps = await _adminClient.ServicePrincipals.GetAsync(req =>
            {
                req.QueryParameters.Filter = $"appId eq '{app.AppId}'";
                req.QueryParameters.Select = new[] { "id" };
            }, ct);
            spId = sps?.Value?.FirstOrDefault()?.Id ?? "";
        }
        catch { }

        var latestSecret = app.PasswordCredentials?
            .OrderByDescending(p => p.EndDateTime)
            .FirstOrDefault();

        return new AppRegistrationInfo
        {
            ObjectId = app.Id ?? "",
            AppId = app.AppId ?? "",
            DisplayName = app.DisplayName ?? "",
            ServicePrincipalId = spId,
            CreatedDateTime = app.CreatedDateTime?.DateTime,
            SecretExpiry = latestSecret?.EndDateTime?.DateTime
        };
    }
}
