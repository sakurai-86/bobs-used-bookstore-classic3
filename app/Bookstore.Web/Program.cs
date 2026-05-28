using System;
using System.IO;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Amazon.Rekognition;
using Amazon.S3;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using Bookstore.Common;
using Bookstore.Data;
using Bookstore.Data.FileServices;
using Bookstore.Data.ImageResizeService;
using Bookstore.Data.ImageValidationServices;
using Bookstore.Data.Repositories;
using Bookstore.Domain;
using Bookstore.Domain.Addresses;
using Bookstore.Domain.Books;
using Bookstore.Domain.Carts;
using Bookstore.Domain.Customers;
using Bookstore.Domain.Orders;
using Bookstore.Domain.ReferenceData;
using Bookstore.Web.Helpers;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using NLog;

using NLog.Config;
using NLog.Targets;
using NLog.Web;

namespace Bookstore.Web;

public class Program
{
    public static void Main(string[] args)
    {
        // -----------------------------------------------------------------------
        // Step 1: Configure NLog early so logging is available from startup.
        // Migrated from: LoggingSetup.ConfigureLogging() called in OWIN Startup.
        // -----------------------------------------------------------------------
        var nlogConfig = new LoggingConfiguration();
        NLog.Targets.Target loggingTarget;

        // Defer full target selection until IConfiguration is available below.
        // A console/debugger target is used as bootstrap so nothing is lost.
        loggingTarget = new NLog.Targets.ConsoleTarget("bootstrap");
        nlogConfig.AddTarget("bootstrap", loggingTarget);
        nlogConfig.LoggingRules.Add(new LoggingRule("*", NLog.LogLevel.Info, loggingTarget));
        LogManager.Configuration = nlogConfig;

        var logger = LogManager.GetCurrentClassLogger();

        try
        {
            var builder = WebApplication.CreateBuilder(args);

            // -----------------------------------------------------------------------
            // Step 2: Configuration - migrated from ConfigurationSetup and web.config.
            // appsettings.json already carries the flat key map from web.config
            // <appSettings> and <connectionStrings>.  AWS SSM parameters are loaded
            // here when the "Services/*" switches are set to "aws" so that the rest
            // of startup can read them via IConfiguration just like the old
            // BookstoreConfiguration static helper did.
            // -----------------------------------------------------------------------
            var configuration = builder.Configuration;

            // Populate BookstoreConfiguration (legacy static helper used by Data/Domain
            // layers that has not yet been fully migrated to IConfiguration injection).
            BookstoreConfiguration.Initialize(configuration);

            if (BookstoreConfiguration.GetSetting("Services/Database") == "aws")
            {
                var rootPath = "/" + Constants.AppName;
                using var ssmClient = new AmazonSimpleSystemsManagementClient();
                var req = new GetParameterRequest
                {
                    Name = $"{rootPath}/Database/ConnectionStrings/BookstoreDatabaseConnection"
                };
                var resp = ssmClient.GetParameterAsync(req).Result;
                BookstoreConfiguration.AddSetting(
                    resp.Parameter.Name.Replace($"{rootPath}/Database/", string.Empty),
                    resp.Parameter.Value);
            }

            if (BookstoreConfiguration.GetSetting("Services/Authentication") == "aws")
            {
                var rootPath = "/" + Constants.AppName;
                using var ssmClient = new AmazonSimpleSystemsManagementClient();
                var req = new GetParametersByPathRequest
                {
                    Path = $"{rootPath}/Authentication/",
                    Recursive = true
                };
                var resp = ssmClient.GetParametersByPathAsync(req).Result;
                foreach (var param in resp.Parameters)
                {
                    BookstoreConfiguration.AddSetting(
                        param.Name.Replace($"{rootPath}/", string.Empty),
                        param.Value);
                }
            }

            if (BookstoreConfiguration.GetSetting("Services/FileService") == "aws")
            {
                var rootPath = "/" + Constants.AppName;
using var ssmClient = new AmazonSimpleSystemsManagementClient();
                var req = new GetParametersByPathRequest
                {
                    Path = $"{rootPath}/Files/",
                    Recursive = true
                };
                var resp = ssmClient.GetParametersByPathAsync(req).Result;
                foreach (var param in resp.Parameters)
                {
                    BookstoreConfiguration.AddSetting(
                        param.Name.Replace($"{rootPath}/", string.Empty),
                        param.Value);
                }
            }

            // -----------------------------------------------------------------------
            // Step 3: Logging - replace NLog bootstrap target with the real target.
            // Migrated from: LoggingSetup.ConfigureLogging() in OWIN Startup.
            // builder.Logging.ClearProviders() removes the default console/debug
            // providers so NLog is the sole sink, mirroring original behaviour.
            // -----------------------------------------------------------------------
            var finalNlogConfig = new LoggingConfiguration();
            NLog.Targets.Target finalTarget;

            if (BookstoreConfiguration.GetSetting("Services/LoggingService") == "aws")
            {
                finalTarget = new DebuggerTarget();
                var awsTargetType = System.Type.GetType("AWS.Logger.NLog.AWSTarget, NLog.AWS.Logger");
                if (awsTargetType != null)
                {
                    var awsInstance = (NLog.Targets.Target)System.Activator.CreateInstance(awsTargetType)!;
                    awsTargetType.GetProperty("LogGroup")?.SetValue(awsInstance, Constants.AppName);
                    finalTarget = awsInstance;
                }
            }
            else
            {
                finalTarget = new DebuggerTarget();
            }

            finalNlogConfig.AddTarget("app", finalTarget);
            finalNlogConfig.LoggingRules.Add(new LoggingRule("*", NLog.LogLevel.Info, finalTarget));
            LogManager.Configuration = finalNlogConfig;

            builder.Logging.ClearProviders();
            builder.Host.UseNLog();

            // -----------------------------------------------------------------------
            // Step 3b: Register EF Core DbContext.
            // Migrated from EF6 ApplicationDbContext(string connectionString) constructor
            // to EF Core DbContextOptions<ApplicationDbContext> pattern.
            // Registration here makes the context available both to ASP.NET Core
            // services and to Autofac (resolved via the shared service provider below).
            // -----------------------------------------------------------------------
            var connectionString = BookstoreConfiguration.GetConnectionString("BookstoreDatabaseConnection");
            builder.Services.AddDbContext<ApplicationDbContext>(options =>
                options.UseSqlServer(connectionString));

            // -----------------------------------------------------------------------
            // Step 4: Autofac as DI container.
            // Migrated from: DependencyInjectionSetup.ConfigureDependencyInjection(app)
            // in OWIN Startup.  Autofac.Extensions.DependencyInjection replaces the
            // old Autofac.Integration.Mvc / Autofac.Integration.Owin pair.
            // ContainerBuilder registration is kept identical to the original so
            // nothing in the Domain / Data layers needs changing.
            // -----------------------------------------------------------------------
            builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());

            builder.Host.ConfigureContainer<ContainerBuilder>(containerBuilder =>
            {
                // Controllers (replaces RegisterControllers for MVC 5)
                containerBuilder.RegisterAssemblyTypes(typeof(Program).Assembly)
                    .Where(t => t.Name.EndsWith("Controller"))
                    .AsSelf();

                // Domain services
                containerBuilder.RegisterType<BookService>().As<IBookService>();
                containerBuilder.RegisterType<OrderService>().As<IOrderService>();
                containerBuilder.RegisterType<ReferenceDataService>().As<IReferenceDataService>();
                containerBuilder.RegisterType<CustomerService>().As<ICustomerService>();
                containerBuilder.RegisterType<AddressService>().As<IAddressService>();
                containerBuilder.RegisterType<ShoppingCartService>().As<IShoppingCartService>();
                containerBuilder.RegisterType<ImageResizeService>().As<IImageResizeService>();

                // Database context - EF Core: ApplicationDbContext is registered via
                // builder.Services.AddDbContext above and is resolved from the ASP.NET
                // Core service provider.  Autofac will delegate to that registration
                // automatically because UseServiceProviderFactory(AutofacServiceProviderFactory)
                // merges both containers.  The explicit Autofac registration is removed
                // to avoid duplicate-registration conflicts.

                // Repositories
                containerBuilder.RegisterType<CustomerRepository>().As<ICustomerRepository>();
                containerBuilder.RegisterType<AddressRepository>().As<IAddressRepository>();
                containerBuilder.RegisterType<BookRepository>().As<IBookRepository>();
                containerBuilder.RegisterType<ShoppingCartRepository>().As<IShoppingCartRepository>();
                containerBuilder.RegisterType<OrderRepository>().As<IOrderRepository>();
                containerBuilder.RegisterType<ReferenceDataRepository>().As<IReferenceDataRepository>();

                // Paginated list
                containerBuilder.RegisterGeneric(typeof(PaginatedList<>))
                    .As(typeof(IPaginatedList<>))
                    .InstancePerLifetimeScope();

                // File service
                if (BookstoreConfiguration.GetSetting("Services/FileService") == "aws")
                {
                    containerBuilder.RegisterType<AmazonS3Client>().As<IAmazonS3>();
                    containerBuilder.RegisterType<S3FileService>().As<IFileService>();
                }
                else
                {
                    // wwwroot/Content is the .NET 8 equivalent of ~/Content
                    var webRootPath = Path.Combine(
                        Directory.GetCurrentDirectory(), "wwwroot", "Content");
                    containerBuilder.RegisterInstance(new LocalFileService(webRootPath))
                        .As<IFileService>();
                }

                // Image validation service
                if (BookstoreConfiguration.GetSetting("Services/ImageValidationService") == "aws")
                {
                    containerBuilder.RegisterType<AmazonRekognitionClient>().As<IAmazonRekognition>();
                    containerBuilder.RegisterType<RekognitionImageValidationService>()
                        .As<IImageValidationService>();
                }
                else
                {
                    containerBuilder.RegisterType<LocalImageValidationService>()
                        .As<IImageValidationService>();
                }

                // Local authentication middleware (only needed in non-aws auth mode)
                if (BookstoreConfiguration.GetSetting("Services/Authentication") != "aws")
                {
                    containerBuilder.RegisterType<LocalAuthenticationMiddleware>();
                }
            });

            // -----------------------------------------------------------------------
            // Step 5: MVC with global filters.
            // Migrated from: FilterConfig.RegisterGlobalFilters(GlobalFilters.Filters)
            // called in Global.asax Application_Start.
            //   - HandleErrorAttribute  -> UseExceptionHandler middleware (Step 9)
            //   - AuthorizeAttribute    -> added as a global filter below
            // -----------------------------------------------------------------------
            builder.Services.AddControllersWithViews(options =>
            {
                // Global authorisation filter - every action requires an authenticated
                // user unless decorated with [AllowAnonymous], matching original behaviour.
                options.Filters.Add(new Microsoft.AspNetCore.Mvc.Authorization.AuthorizeFilter());
            });

            // -----------------------------------------------------------------------
            // Step 6: Authentication.
            // Migrated from: AuthenticationConfig.ConfigureAuthentication(app) in
            // OWIN Startup, which branched on Services/Authentication == "aws".
            // -----------------------------------------------------------------------
            if (BookstoreConfiguration.GetSetting("Services/Authentication") == "aws")
            {
                // Cognito OpenIdConnect path
                builder.Services
                    .AddAuthentication(options =>
                    {
                        options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                        options.DefaultChallengeScheme =
                            OpenIdConnectDefaults.AuthenticationScheme;
                    })
                    .AddCookie(options =>
                    {
                        options.LoginPath = "/Authentication/Login";
                    })
                    .AddOpenIdConnect(options =>
                    {
                        options.ClientId = BookstoreConfiguration.GetSetting(
                            "Authentication/Cognito/LocalClientId");
                        options.MetadataAddress = BookstoreConfiguration.GetSetting(
                            "Authentication/Cognito/MetadataAddress");
                        options.ResponseType = OpenIdConnectResponseType.Code;
                        options.UsePkce = true;          // replaces RedeemCode=true
                        options.Scope.Add("openid");
                        options.Scope.Add("profile");
                        options.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                        options.UseTokenLifetime = false;
                        options.SaveTokens = true;
                        options.TokenValidationParameters = new TokenValidationParameters
                        {
                            NameClaimType = "cognito:username",
                            RoleClaimType = "cognito:groups"
                        };

                        // Migrated Notifications: RedirectToIdentityProvider & AuthorizationCodeReceived
                        options.Events = new OpenIdConnectEvents
                        {
                            OnRedirectToIdentityProvider = ctx =>
                            {
                                // Preserve the return URL in the redirect_uri so Cognito
                                // sends the user back to the page they were trying to reach.
                                var returnUrl = ctx.HttpContext.Request.GetReturnUrl();
                                if (!string.IsNullOrEmpty(returnUrl))
                                {
                                    ctx.ProtocolMessage.RedirectUri = returnUrl;
                                }
                                return Task.CompletedTask;
                            },
                            OnAuthorizationCodeReceived = ctx =>
                            {
                                var returnUrl = ctx.HttpContext.Request.GetReturnUrl();
                                if (!string.IsNullOrEmpty(returnUrl))
                                {
                                    ctx.TokenEndpointRequest!.RedirectUri = returnUrl;
                                }
                                return Task.CompletedTask;
                            },
                            // Migrated SecurityTokenValidated: create/update customer record
                            OnTokenValidated = async ctx =>
                            {
                                var service = ctx.HttpContext.RequestServices
                                    .GetRequiredService<ICustomerService>();

                                var identity = (ClaimsIdentity)ctx.Principal!.Identity!;

                                var dto = new CreateOrUpdateCustomerDto(
                                    identity.GetSub(),
                                    identity.Name!,
                                    identity.FindFirst(c => c.Type.Contains("givenname"))!.Value,
                                    identity.FindFirst(c => c.Type.Contains("surname"))!.Value);

                                await service.CreateOrUpdateCustomerAsync(dto);
                            }
                        };
                    });
            }
            else
            {
                // Local authentication path - cookie only; the LocalAuthenticationMiddleware
                // is inserted into the pipeline in Step 10 below.
                builder.Services
                    .AddAuthentication(options =>
                    {
                        options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                    })
                    .AddCookie(options =>
                    {
                        options.LoginPath = "/Authentication/Login";
                    });
            }

            // -----------------------------------------------------------------------
            // Step 7: Build the application.
            // -----------------------------------------------------------------------
            var app = builder.Build();

            // -----------------------------------------------------------------------
            // Step 7b: Seed the database (replaces EF6 DropCreateDatabaseIfModelChanges
            // initializer which ran automatically on first DbContext access).
            // -----------------------------------------------------------------------
            using (var scope = app.Services.CreateScope())
            {
                var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                BookstoreDbInitializer.Seed(dbContext);
            }

            // -----------------------------------------------------------------------
            // Step 8: Exception handling.
            // Migrated from:
            //   - FilterConfig HandleErrorAttribute (registered globally)
            //   - Global.asax Application_Error which logged via NLog
            // In production the exception handler middleware catches unhandled
            // exceptions, logs them with NLog (matching Application_Error behaviour)
            // and re-executes the pipeline at /Home/Error.
            // -----------------------------------------------------------------------
            if (app.Environment.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }
            else
            {
                app.UseExceptionHandler(errorApp =>
                {
                    errorApp.Run(async context =>
                    {
                        // Log the exception with NLog, mirroring Application_Error
                        var exceptionHandlerFeature =
                            context.Features.Get<IExceptionHandlerFeature>();
                        if (exceptionHandlerFeature?.Error is not null)
                        {
                            var errorLogger = LogManager.GetCurrentClassLogger();
                            errorLogger.Error(exceptionHandlerFeature.Error);
                        }

                        // Redirect to the error page
                        context.Response.Redirect("/Home/Error");
                        await Task.CompletedTask;
                    });
                });

                // HSTS (not present in the OWIN app; recommended for .NET 8 prod)
                app.UseHsts();
            }

            // -----------------------------------------------------------------------
            // Step 9: Core middleware pipeline.
            // Ordering mirrors the original OWIN pipeline:
            //   1. HTTPS redirection
            //   2. Static files  (replaces bundled script/style delivery for dev)
            //   3. Routing
            //   4. Authentication  <- must come before Authorization
            //   5. Local auth middleware (non-aws only)
            //   6. Authorization
            //   7. Controller endpoints with area + conventional routes
            //
            // BundleConfig is intentionally omitted: .NET 8 serves static assets
            // directly from wwwroot.  A follow-up task should evaluate
            // WebOptimizer or LibMan for CSS/JS bundling/minification.
            // -----------------------------------------------------------------------
            app.UseHttpsRedirection();
            app.UseStaticFiles();

            app.UseRouting();

            app.UseAuthentication();

            // Migrated from: AuthenticationConfig.ConfigureLocalAuthentication which
            // called app.UseMiddlewareFromContainer<LocalAuthenticationMiddleware>().
            if (BookstoreConfiguration.GetSetting("Services/Authentication") != "aws")
            {
                app.UseMiddleware<LocalAuthenticationMiddleware>();
            }

            app.UseAuthorization();

            // -----------------------------------------------------------------------
            // Step 10: Routing - migrated from RouteConfig.RegisterRoutes and
            // AdminAreaRegistration.RegisterArea.
            //
            // Original RouteConfig:
            //   routes.IgnoreRoute("{resource}.axd/{*pathInfo}") - not needed in .NET 8
            //   routes.MapRoute("Default", "{controller}/{action}/{id}", ...)
            //
            // Original AdminAreaRegistration:
            //   context.MapRoute("Admin_default", "Admin/{controller}/{action}/{id}", ...)
            // -----------------------------------------------------------------------
            app.MapControllerRoute(
                name: "Admin_default",
                pattern: "{area:exists}/{controller=Dashboard}/{action=Index}/{id?}",
                defaults: new { area = "Admin" }
            );

            app.MapControllerRoute(
                name: "Default",
                pattern: "{controller=Home}/{action=Index}/{id?}"
            );

            app.Run();
        }
        catch (Exception ex)
        {
            // Catch startup failures and log them before the process exits.
            logger.Fatal(ex, "Application terminated unexpectedly during startup.");
            throw;
        }
        finally
        {
            // Flush all NLog targets before process exit.
            LogManager.Shutdown();
        }
    }
}
