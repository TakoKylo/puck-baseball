using UnityEngine;

namespace PuckBaseball
{
    // Pitching by hand, ported from PuckSlapball by lanedav51 (github.com/lanedav51/PuckSlapball) with
    // their permission. The pitcher has the ball at the end of the stick, holds a button, swings it and
    // lets go. The fastest moment of the swing decides: its speed is the speed of the pitch, and where
    // the hand was is where it goes. The sort of pitch they chose decides how it flies.
    //
    // This file is what both sides need. The server's half is PitchingServer, the clients' are
    // PitchInput and PitchView.
    public static class Pitching
    {
        public readonly struct Sort
        {
            public readonly string Name, Does;
            public readonly float Speed;    // of what the swing is worth
            public readonly Vector2 Break;  // m/s² to the pitcher's left, and up

            public Sort(string name, string does, float speed, float left, float up)
            {
                Name = name;
                Does = does;
                Speed = speed;
                Break = new Vector2(left, up);
            }
        }

        // What a pitcher can choose from. Left and right are as the pitcher sees them.
        public static readonly Sort[] Sorts =
        {
            new Sort("Heater",  "fast and straight",  1.00f,  0f,  3.3f),
            new Sort("Hammer",  "drops",              0.86f,  0f, -6.0f),
            new Sort("Sweeper", "breaks left",        0.90f,  8f, -0.7f),
            new Sort("Tailer",  "breaks right",       0.90f, -8f, -0.7f),
            new Sort("Floater", "slow, to fool them", 0.68f,  0f,  0.0f),
        };
        public const float TakeDistance = 3.5f; // from the mound: this close, the pitcher gets the ball in hand
        public const int Floater = 4;
        public const byte NoSort = 255; // shot off the mound with the stick

        // m/s, on average between the hand and the plate. Slapball throws from 12 m away and this mound
        // is 19 m out, so the ball is faster here and takes about as long.
        private const float SLOWEST = 19f, FASTEST = 30f, LIMIT = 15f;
        private const float SWING_FROM = 7f, SWING_FULL = 30f; // m/s of the hand

        // How much of a full swing it was, 0 to 1.
        public static float Effort(float handSpeed) => Mathf.InverseLerp(SWING_FROM, SWING_FULL, handSpeed);

        public static float Speed(int sort, float effort, float tired) =>
            Mathf.Max(LIMIT, Mathf.Lerp(SLOWEST, FASTEST, effort) * Sorts[sort].Speed * (1f - 0.14f * tired));

        // Where a pitch goes, in fractions of the strike zone. hand: metres to the pitcher's left of the
        // line to the plate, and above their feet. wild: -1 to 1 each. Flat out is hard to place, and so
        // is anything with a tired arm.
        public static Vector2 Target(Vector2 hand, float effort, float tired, Vector2 wild)
        {
            var target = new Vector2(
                Mathf.Clamp(hand.x * 1.07f, -1.9f, 1.9f),
                Mathf.Lerp(-1.44f, 1.56f, Mathf.InverseLerp(0.45f, 2.1f, hand.y)));
            return target + wild * (0.12f + 0.52f * Mathf.InverseLerp(0.7f, 1f, effort) + 0.52f * tired);
        }

        // How tired an arm is, 0 to 1, after this many pitches in a game: slower and wilder. An arm lasts
        // longer in a game of more than three innings.
        public static float Tired(int pitches, int innings) =>
            Mathf.InverseLerp(25f, 60f, pitches * 3f / Mathf.Max(3, innings));
    }

    // The strike zone. The server calls it and clients draw it. It faces the mound, and across is to
    // the pitcher's left.
    public static class StrikeZoneShape
    {
        public static readonly Vector3 Center = new Vector3(-0.474f, 1.2f, 0.54f);
        public static readonly Vector3 Half = new Vector3(0.65f, 0.75f, 0.5f);
        public static readonly Quaternion Rotation = Quaternion.Euler(0f, -44.87f, 0f);
        private static readonly Quaternion Inverse = Quaternion.Inverse(Rotation);

        public static Vector3 ToLocal(Vector3 world) => Inverse * (world - Center);

        // Across and up from the middle of the zone: 1 is the edge.
        public static Vector3 PointAt(float across, float up) =>
            Center + Rotation * new Vector3(across * Half.x, up * Half.y, 0f);

        public static Vector2 Fractions(Vector3 world)
        {
            Vector3 local = ToLocal(world);
            return new Vector2(local.x / Half.x, local.y / Half.y);
        }
    }

    // The throw button. Dropped: a menu opened or the like, so it isn't a throw.
    public enum Grip : byte { Released, Held, Dropped }

    // Played: the pitch is over, but the batter is still in the box, because the ball goes foul or the pitcher
    // has thrown it to a base. Versions that don't know it only have to see that it isn't None.
    public enum PitchStage : byte { None, Ready, Flying, Played }

    // Message names, and the first byte of View. Older versions of the mod ignore both messages.
    public static class PitchProtocol
    {
        // Client to server, when one of them changes: grip, sort. Also the answer to the first View: it
        // tells the server that this client pitches by hand.
        public const string Hand = "baseball:PitchHand";
        public const string View = "baseball:PitchView"; // server to clients

        public const byte State = 0;    // stage, who has the ball in hand, how tired they are (0 to 100), tenths of a second until they may pitch
        public const byte Thrown = 1;   // sort or NoSort, m/s as it left the hand
        public const byte Crossed = 2;  // where it came past the plate: metres across and up from the middle of the zone

        public const ulong Nobody = ulong.MaxValue;
    }
}
