using System.Runtime.InteropServices;

namespace Solidworks_MCP_NET.Services;

/// <summary>
/// Owns the late-bound COM connection to SolidWorks. Late binding (dynamic) avoids a hard dependency on
/// the SolidWorks interop assemblies, so the server builds on machines without SolidWorks installed.
/// </summary>
public sealed class SolidWorksSession
{
    private const string ProgId = "SldWorks.Application";
    private readonly object _gate = new();
    private dynamic? _app;

    /// <summary>All SolidWorks COM calls are serialised through this lock.</summary>
    public T Run<T>(Func<dynamic, T> action)
    {
        lock (_gate) return action(Connect());
    }

    public dynamic Connect()
    {
        lock (_gate)
        {
            if (_app is not null)
            {
                try { _ = _app.RevisionNumber(); return _app; }
                catch { _app = null; }
            }

            var type = Type.GetTypeFromProgID(ProgId)
                ?? throw new SwException("SolidWorks is not installed (COM class SldWorks.Application not registered).");
            // For this out-of-process server, CreateInstance attaches to a running SolidWorks or launches one.
            // Wrapped in ComDispatch: the built-in dynamic COM binder fails against SolidWorks 2026 (see ComDispatch).
            dynamic app = new ComDispatch(Activator.CreateInstance(type)
                ?? throw new SwException("Could not create the SolidWorks COM object."));
            app.Visible = true;
            _app = app;
            return app;
        }
    }

    public string Revision() => Run(app => (string)app.RevisionNumber());

    public dynamic ActiveDoc(dynamic app)
    {
        dynamic? doc = app.ActiveDoc;
        return doc ?? throw new SwException("No active document. Open or create one first.");
    }
}

public sealed class SwException(string message) : Exception(message);
