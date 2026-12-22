using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Kale.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Xunit;

namespace Jellyfin.Plugin.Kale.Tests;

/// <summary>
/// Released apps keep calling the plugin long after it updates itself on their server (kale#344).
/// Every call in <c>app-contract.json</c> must still have a route, and that route must be no stricter
/// than the caller the app makes it as: an app calling as a member must not meet an admin-only route,
/// and one calling with no session must meet an anonymous one. The answers themselves are checked on a
/// real server by <c>sandbox_e2e.py</c>; this catches a moved or tightened route without one.
/// </summary>
public class AppContractTests
{
    public static IEnumerable<object[]> Calls()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(ContractPath()));
        return doc.RootElement.GetProperty("calls").EnumerateArray()
            .Select(c => (Call: c.GetProperty("call").GetString()!, As: c.GetProperty("as").GetString()!))
            .Distinct()
            .Select(c => new object[] { c.Call, c.As })
            .ToList();
    }

    [Theory]
    [MemberData(nameof(Calls))]
    public void TheRouteIsThereAndNoStricterThanTheApp(string call, string caller)
    {
        var (method, route) = (call.Split(' ')[0], call.Split(' ')[1]);
        var sample = route.TrimStart('/').Replace("{id}", "6e519877-6d61-4016-957f-10a897d9d7ce").Replace("{n}", "603");
        var action = Actions()
            .Where(a => a.Method == method && a.Pattern.IsMatch(sample))
            .OrderByDescending(a => a.Literal) // ASP.NET prefers the most literal template
            .FirstOrDefault();
        Assert.True(action is not null, $"{call}: no route answers it any more");

        var policies = action!.Authorize.Select(a => a.Policy).ToList();
        switch (caller)
        {
            case "anyone":
                Assert.True(action.Anonymous, $"{call}: the app calls it with no session, and it now needs one");
                break;
            case "member":
                Assert.True(action.Anonymous || policies.All(p => p is null),
                    $"{call}: the app calls it as any signed-in person, and it now needs {string.Join(", ", policies)}");
                break;
            case "admin":
                break;
            default:
                Assert.Fail($"{call}: unknown caller '{caller}' in app-contract.json");
                break;
        }
    }

    [Fact]
    public void TheContractIsNotEmpty() => Assert.True(Calls().Count() >= 28, "app-contract.json lost its calls");

    private sealed record Action(string Method, Regex Pattern, int Literal, bool Anonymous, List<AuthorizeAttribute> Authorize);

    private static IEnumerable<Action> Actions()
    {
        foreach (var controller in typeof(KaleController).Assembly.GetTypes().Where(t => typeof(ControllerBase).IsAssignableFrom(t)))
        {
            var prefix = controller.GetCustomAttribute<RouteAttribute>()?.Template ?? string.Empty;
            foreach (var m in controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                foreach (var http in m.GetCustomAttributes<HttpMethodAttribute>())
                {
                    var template = string.Join('/', new[] { prefix, http.Template ?? string.Empty }.Where(s => s.Length > 0));
                    var regex = "^" + Regex.Replace(Regex.Escape(template), @"\\\{[^}:]+(:int)?}", x => x.Groups[1].Success ? @"\d+" : "[^/]+") + "$";
                    yield return new Action(
                        http.HttpMethods.Single(),
                        new Regex(regex, RegexOptions.IgnoreCase),
                        Regex.Replace(template, @"\{[^}]+}", string.Empty).Length,
                        m.GetCustomAttribute<AllowAnonymousAttribute>() is not null || controller.GetCustomAttribute<AllowAnonymousAttribute>() is not null,
                        controller.GetCustomAttributes<AuthorizeAttribute>().Concat(m.GetCustomAttributes<AuthorizeAttribute>()).ToList());
                }
            }
        }
    }

    private static string ContractPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "app-contract.json");
            if (File.Exists(path))
            {
                return path;
            }
        }

        throw new FileNotFoundException("app-contract.json, above " + AppContext.BaseDirectory);
    }
}
