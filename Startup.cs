using System;
using System.IO;
using System.Reflection;
using Coflnet.Sky.Proxy.Models;
using Coflnet.Sky.Proxy.Services;
using Coflnet.Sky.Core;
using Coflnet.Sky.Updater;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Coflnet.OpenApi;
using Microsoft.OpenApi;
using Prometheus;
using StackExchange.Redis;

namespace Coflnet.Sky.Proxy
{
    public class Startup
    {
        public Startup(IConfiguration configuration)
        {
            Configuration = configuration;
        }

        public IConfiguration Configuration { get; }

        // This method gets called by the runtime. Use this method to add services to the container.
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddControllers().AddNewtonsoftJson();
            services.AddSwaggerGen(c =>
            {
                c.SwaggerDoc("v1", new OpenApiInfo { Title = "SkyProxy", Version = "v1" });
                // Dictionary<string, object> values otherwise become a null-only schema (enum: [null]) that
                // openapi-generator turns into C# that does not compile.
                c.DocumentFilter<NullOnlySchemaDocumentFilter>();
                // Set the comments path for the Swagger JSON and UI.
                var xmlFile = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
                var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
                c.IncludeXmlComments(xmlPath);
            });

            // validate eagerly so invalid TLS settings fail at startup; the string is rebuilt per
            // DbContext below so a reloaded DB_CONNECTION (OpenBao refresh) reaches new requests
            DbConnectionString.Build(Configuration);
            // Replace 'YourDbContext' with the name of your own DbContext derived class.
            services.AddDbContext<ProxyDbContext>(
                dbContextOptions =>
                {
                    var connectionString = DbConnectionString.Build(Configuration);

                    dbContextOptions.UseNpgsql(connectionString);

                    if (IsCockroach(connectionString))
                    {
                        dbContextOptions.ReplaceService<IHistoryRepository, CockroachHistoryRepository>();
                    }

                    dbContextOptions
                        .EnableSensitiveDataLogging(Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") == Environments.Development)
                        .EnableDetailedErrors();
                }
            );
            services.AddHostedService<BaseBackgroundService>();
            services.AddJaeger(Configuration);
            services.AddTransient<BaseService>();
            services.AddSingleton<NameProducer>();
            services.AddSingleton<IMinecraftApiClient, MinecraftApiClient>();
            services.AddSingleton<INameProducer, NameProducer>();
            services.AddHostedService<BaseBackgroundService>();
            services.AddSingleton<HypixelBackgroundService>();
            services.AddHostedService(sp => sp.GetService<HypixelBackgroundService>());
            services.AddScoped<KeyManager>();
            services.AddSingleton<IIpRetriever, IpRetriever>();
            services.AddSingleton<Coflnet.Sky.Updater.CancelledAuctionDetector>(sp => new Coflnet.Sky.Updater.CancelledAuctionDetector(
                new System.Net.Http.HttpClient(), Configuration, sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Coflnet.Sky.Updater.CancelledAuctionDetector>>()));
            services.AddSingleton<MissingChecker>();
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton(sp => RequestLimitOptions.Load(Configuration, sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RequestLimitOptions>>()));
            services.AddSingleton(sp => FollowUpOptions.Load(Configuration, sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<FollowUpOptions>>()));
            services.AddSingleton(sp => new RequestBudget(sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<RequestLimitOptions>().RequestsPerSecond, sp.GetRequiredService<RequestLimitOptions>().ReservedForHints));
            services.AddSingleton<HintBudgetGate>();
            services.AddSingleton<ListingFollowUp>();
            services.AddSingleton<Coflnet.Sky.Kafka.KafkaCreator>();
            services.AddSingleton<ConnectionMultiplexer>(sp =>
            {
                return  ConnectionMultiplexer.Connect(Configuration["REDIS_HOST"]);
            });

            services.AddResponseCaching();
            services.AddResponseCompression();
        }

        internal static bool IsCockroach(string connectionString)
            => connectionString.Contains("cockroach", StringComparison.OrdinalIgnoreCase)
                || connectionString.Contains("26257");

        // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            if (env.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }
            app.UseSwagger();
            app.UseSwaggerUI(c =>
            {
                c.SwaggerEndpoint("/swagger/v1/swagger.json", "SkyProxy v1");
                c.RoutePrefix = "api";
            });

            app.UseResponseCaching();
            app.UseResponseCompression();

            app.UseRouting();

            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapMetrics();
                endpoints.MapControllers();
                endpoints.MapGet("/health/ready", DatabaseReadiness.HandleAsync);
            });
        }
    }
}
