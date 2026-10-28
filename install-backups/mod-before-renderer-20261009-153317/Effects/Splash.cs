using Sandbox.Game.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VRage.Utils;
using VRageMath;
using Jakaria.Components;
using VRageRender;
using Sandbox.ModAPI;
using VRage.Game;
using Jakaria.SessionComponents;

namespace Jakaria
{
    /// <summary>
    /// Expanding ripple decal on the fluid surface plus a splash sound. The quad is positioned every tick by <see cref="WaterEffectsComponent"/>.
    /// </summary>
    public class Splash
    {
        public Vector3D Position;
        public float Radius;

        public int Life = 1;
        public int MaxLife;

        public MyBillboard Billboard;

        private WaterRenderSessionComponent _renderComponent;

        public Splash(Vector3D position, float radius = 1f, float volume = 1f)
        {
            this.Position = position;
            this.Radius = radius;
            MaxLife = (int)MyUtils.GetRandomFloat(60, 80);

            _renderComponent = Session.Instance.Get<WaterRenderSessionComponent>();

            Billboard = new MyBillboard()
            {
                Material = WaterData.SplashMaterial,
                CustomViewProjection = -1,
                ColorIntensity = _renderComponent.AmbientColorIntensity,
                Color = WaterData.WhiteColor,
                UVSize = Vector2.One,
                //Degenerate (invisible) until the effects component places it on the surface
                Position0 = position,
                Position1 = position,
                Position2 = position,
                Position3 = position,
            };

            MyTransparentGeometry.AddBillboard(Billboard, true);

            if (volume != 0)
            {
                WaterSoundComponent soundComponent = Session.Instance.TryGet<WaterSoundComponent>();

                if (soundComponent != null)
                {
                    //Splashes are created from worker threads during the grid buoyancy pass, audio must run on the game thread
                    MyAPIGateway.Utilities.InvokeOnGameThread(() =>
                    {
                        soundComponent.PlaySplash(position, volume);
                    });
                }
            }
        }
    }
}
