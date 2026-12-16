using System.Linq;
using Frosty.Sdk;
using Frosty.Sdk.IO;

namespace Frosty.ModSupport.Mod.Resources;

public class FsFileModResource : BaseModResource
{
    public override ModResourceType Type => ModResourceType.FsFile;
    
    public FsFileModResource(DataStream inStream)
        : base(inStream)
    {
    }

    public FsFileModResource(int inResourceIndex, string inName, Sha1 inSha1, long inOriginalSize,
        ResourceFlags inFlags = 0)
        : base(inResourceIndex, inName, inSha1, inOriginalSize, inFlags, 0,
            string.Empty, Enumerable.Empty<int>(), Enumerable.Empty<int>())
    {
    }
}