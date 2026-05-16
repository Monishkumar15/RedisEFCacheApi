using RedisEFCacheApi.Models.DTOs;

namespace RedisEFCacheApi.Services;

public interface IAuthService
{
    Task<LoginResponse> RegisterAsync(RegisterRequest request);
    Task<LoginResponse> LoginAsync(LoginRequest request);
}
