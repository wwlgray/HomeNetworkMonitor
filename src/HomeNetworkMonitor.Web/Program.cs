// The hosted Home Network Monitor site. For now this holds only the database scripts and the
// script runner; the site's pages, push endpoint and login are added next.

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
app.MapGet("/", () => "Home Network Monitor");
app.Run();
