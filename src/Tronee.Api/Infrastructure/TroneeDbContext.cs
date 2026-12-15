using Microsoft.EntityFrameworkCore;

namespace Tronee.Api.Infrastructure;

public sealed class TroneeDbContext(DbContextOptions<TroneeDbContext> options) : DbContext(options);
