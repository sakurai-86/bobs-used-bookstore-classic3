using Bookstore.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Bookstore.Web.Controllers
{
    public class AuthenticationController : Controller
    {
        [AllowAnonymous]
        public IActionResult Login(string redirectUri = null)
        {
            if (string.IsNullOrWhiteSpace(redirectUri)) return RedirectToAction("Index", "Home");

            return Redirect(redirectUri);
        }

        public IActionResult LogOut()
        {
            return BookstoreConfiguration.GetSetting("Services/Authentication") == "aws"
                ? CognitoSignOut()
                : LocalSignOut();
        }

        private IActionResult LocalSignOut()
        {
            // Delete the local-auth cookie by expiring it
            if (Request.Cookies["LocalAuthentication"] != null)
            {
                Response.Cookies.Append(
                    "LocalAuthentication",
                    string.Empty,
                    new CookieOptions { Expires = System.DateTimeOffset.UtcNow.AddDays(-1) });
            }

            return RedirectToAction("Index", "Home");
        }

        private IActionResult CognitoSignOut()
        {
            // Delete the ASP.NET Core auth cookie
            if (Request.Cookies[".AspNetCore.Cookies"] != null)
            {
                Response.Cookies.Append(
                    ".AspNetCore.Cookies",
                    string.Empty,
                    new CookieOptions { Expires = System.DateTimeOffset.UtcNow.AddDays(-1) });
            }

            var domain = BookstoreConfiguration.GetSetting("Authentication/Cognito/CognitoDomain");
            var clientId = BookstoreConfiguration.GetSetting("Authentication/Cognito/LocalClientId");
            var logoutUri = $"{Request.Scheme}://{Request.Host}/";

            return Redirect($"{domain}/logout?client_id={clientId}&logout_uri={logoutUri}");
        }
    }
}
