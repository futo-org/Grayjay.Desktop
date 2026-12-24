using Grayjay.ClientServer.Exceptions;
using Grayjay.ClientServer.Models;
using Grayjay.ClientServer.States;
using Grayjay.Desktop.POC.Port.States;
using Grayjay.Engine.Models.Feed;
using Grayjay.Engine.Pagers;
using Microsoft.AspNetCore.Mvc;

namespace Grayjay.ClientServer.Controllers
{
    [Route("[controller]/[action]")]
    public class ShortsController : ControllerBase
    {
        public class ShortsState
        {
            public IPager<PlatformContent> ShortsPager { get; set; }
            public object ShortsPagerLock { get; } = new object();
        }

        private IPager<PlatformContent> EnsureShortsPager() => this.State().ShortsState.ShortsPager ?? throw new BadHttpRequestException("No shorts loaded");

        [HttpGet]
        public async Task<PagerResult<PlatformContent>> ShortsLoad()
        {
            await StatePlatform.WaitForStartup();
            var state = this.State().ShortsState;
            try
            {
                var pager = StatePlatform.GetShorts();
                lock (state.ShortsPagerLock)
                {
                    state.ShortsPager = pager;
                    return pager.AsPagerResult();
                }
            }
            catch (Exception ex)
            {
                throw DialogException.FromException("Failed to get shorts", ex);
            }
        }
        [HttpGet]
        public PagerResult<PlatformContent> ShortsNextPage()
        {
            var state = this.State().ShortsState;
            try
            {
                lock (state.ShortsPagerLock)
                {
                    var shorts = EnsureShortsPager();
                    shorts.NextPage();
                    return shorts.AsPagerResult();
                }
            }
            catch (Exception ex)
            {
                return new PagerResult<PlatformContent>()
                {
                    Results = new PlatformContent[0],
                    HasMore = false,
                    Exception = ex.Message
                };
            }
        }
    }
}
