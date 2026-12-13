using System;
using System.Collections.Generic;
using System.Text;

namespace Engine.Graphics;


public class SunLight : LightSource {

    [Hide] public Quaternion Rotation => gameObject.Transform.Rotation;

    /// <summary>
    /// Draw the bright solar disc in the sky. The light itself, its shadows and the sky's
    /// halo are unaffected — this only hides the disc, for overcast or stylised skies.
    /// A sky material that declares uDrawSunDisk receives it every frame.
    /// </summary>
    public bool DrawSunDisk = false;

}
