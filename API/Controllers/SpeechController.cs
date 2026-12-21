using Microsoft.AspNetCore.Mvc;
using MultiTerminal.MCPServer.Services;

namespace MultiTerminal.API.Controllers
{
    /// <summary>
    /// The plugin's Stop hook hands MT each finished reply here (ticket 733eeaf4). MT says it aloud only in a pane whose
    /// speaker the Owner turned on. The text is never stored or logged, and the answer does not say whether it was spoken.
    /// </summary>
    [ApiController]
    [Route("api/speech")]
    public class SpeechController : ControllerBase
    {
        private const int MaxBodyBytes = 1_000_000;

        private readonly MessageBroker _broker;

        public SpeechController(MessageBroker broker)
        {
            _broker = broker;
        }

        [HttpPost("reply")]
        [RequestSizeLimit(MaxBodyBytes)]
        public IActionResult Reply([FromBody] SpokenReplyRequest request)
        {
            if (string.IsNullOrWhiteSpace(request?.DocId) || string.IsNullOrWhiteSpace(request.Text))
                return Problem(detail: "docId and text are required", statusCode: 400);
            _broker.SpokenReplyReceived?.Invoke(request.DocId, request.Text);
            return NoContent();
        }
    }

    public class SpokenReplyRequest
    {
        public string DocId { get; set; }

        public string Text { get; set; }
    }
}
